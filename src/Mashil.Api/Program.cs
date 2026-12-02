using System.Text;
using Mashil.Api.Admin;
using Mashil.Api.Auth;
using Mashil.Api.Endpoints;
using Mashil.Api.Ops;
using Mashil.Domain;
using Mashil.Infrastructure;
using Mashil.Infrastructure.Identity;
using Mashil.Infrastructure.Routing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false); // "Server: Kestrel" 을 알리지 않는다

    // 운영은 콘솔 JSON 한 줄씩 (docker logs → 수집기), 개발은 사람이 읽는 텍스트. Error 이상은 Sentry 로도 (DSN 이 있을 때)
    builder.Host.UseSerilog((ctx, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .WriteToMashilConsole(ctx.HostingEnvironment)
        .WriteToSentryIfEnabled(ctx.Configuration));
    builder.WebHost.UseMashilSentry(builder.Configuration); // NFR-10, Sentry:Dsn 이 없으면 아무것도 안 함

    // 프록시(Caddy) 뒤 클라이언트 IP + 요청 빈도 제한 (RateLimiting:*, ForwardedHeaders:*)
    builder.Services.AddMashilForwardedHeaders(builder.Configuration);
    builder.Services.AddMashilRateLimiting(builder.Configuration);

    // --- DB ---
    var connStr = builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
    // 연결 풀 기본 최대가 100 이라 Postgres max_connections(기본 100)를 API 혼자 다 채울 수 있다 (부하 테스트에서 워커·psql 이
    // "too many clients" 로 막힘). 연결 문자열에 따로 적지 않았으면 40 으로 — 600 req/s 에서도 동시 사용은 평균 10 안팎.
    var pool = new Npgsql.NpgsqlConnectionStringBuilder(connStr);
    if (!connStr.Contains("Pool Size", StringComparison.OrdinalIgnoreCase) && !connStr.Contains("MaxPoolSize", StringComparison.OrdinalIgnoreCase))
    {
        pool.MaxPoolSize = builder.Configuration.GetValue("Database:MaxPoolSize", 40);
        connStr = pool.ConnectionString;
    }

    builder.Services.AddAppStatus(builder.Configuration); // 점검 모드 (/api/app/status)
    builder.Services.AddAdminServices(builder.Configuration); // 관리자 데이터 작업 큐 (임포트·재정규화, ADM-05)
    builder.Services.AddAppVersion(builder.Configuration); // 앱 버전 정책 (/api/app/version)
    builder.Services.AddAppLinks(builder.Configuration);   // 공유 링크 → 앱 (/.well-known/assetlinks.json 등)
    // 도보 경로 (OpenStreetMap). Routing:Enabled 로 끄고 켠다
    builder.Services.Configure<WalkRoutingOptions>(builder.Configuration.GetSection(WalkRoutingOptions.Section));
    builder.Services.AddScoped<WalkRouter>();
    builder.Services.AddHostedService<WalkNetworkCheck>(); // 도로망이 비면 Error 로그

    builder.Services.AddDbContext<MashilDbContext>(opt =>
        opt.UseNpgsql(connStr, npg => npg.UseNetTopologySuite()));

    // --- 인증: 마실 JWT (HS256) + OAuth 검증 서비스 (P4) ---
    builder.Services.AddSingleton(TimeProvider.System);
    // 전국 화장실 목록과 평점 집계 (기기에서 근처 찾기: 위치를 서버로 보내지 않는다)
    builder.Services.AddSingleton<ToiletSnapshotProvider>();
    builder.Services.AddSingleton<ToiletStatsProvider>();
    builder.Services.AddHostedService<ToiletSnapshotWarmup>();
    builder.Services.AddMashilIdentity(builder.Configuration);
    var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>()
        ?? throw new InvalidOperationException("Jwt section missing");
    if (string.IsNullOrWhiteSpace(jwt.SigningKey) || jwt.SigningKey.Length < 32)
        throw new InvalidOperationException("Jwt:SigningKey must be set (>= 32 chars).");

    // 레거시 이메일·비밀번호 로그인 — 웹이 OAuth 로 옮겨 갈 때까지 개발 환경에서만 (USR-01: 폐지)
    builder.Services.AddSingleton<IPasswordHasher<UserProfile>, PasswordHasher<UserProfile>>();

    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(opts =>
        {
            opts.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwt.Issuer,
                ValidAudience = jwt.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ClockSkew = TimeSpan.FromSeconds(30),
            };
            opts.Events = new JwtBearerEvents
            {
                // 탈퇴한 사용자의 남은 Access Token 을 즉시 무효화 (만료까지 기다리지 않음)
                OnTokenValidated = async ctx =>
                {
                    var id = ctx.Principal?.TryGetUserId();
                    var db = ctx.HttpContext.RequestServices.GetRequiredService<MashilDbContext>();
                    var active = id is not null && await db.UserProfiles
                        .AnyAsync(u => u.Id == id && u.Status == UserStatus.Active, ctx.HttpContext.RequestAborted);
                    if (!active) ctx.Fail("user inactive");
                },
                // 클라이언트가 갱신할지 판단할 수 있게 만료를 알려 준다 (SD-11)
                OnChallenge = ctx =>
                {
                    if (ctx.AuthenticateFailure is SecurityTokenExpiredException)
                        ctx.Response.Headers["X-Auth-Error"] = "token_expired";
                    return Task.CompletedTask;
                },
            };
        });

    builder.Services.AddAuthorization(opt =>
    {
        opt.AddPolicy("Admin", p => p.RequireRole(UserRole.Admin.ToString()));
    });

    // --- JSON: enum 은 문자열로 주고받는다 (웹이 "Pending", "Update" 같은 문자열을 씀) ---
    builder.Services.ConfigureHttpJsonOptions(o =>
    {
        o.SerializerOptions.Converters.Add(new Mashil.Api.ChangeRequestKindJsonConverter()); // "Update" → Edit (G3)
        o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

    // 지오코딩·일일 임포트는 Mashil.Worker 가 실행한다 (OPS-01). API 배포가 백그라운드 작업을 끊지 않도록 분리.

    // --- CORS (dev) ---
    // --- CORS: Cors:Origins (쉼표 구분). 기본은 vite dev 서버 ---
    var corsOrigins = (builder.Configuration["Cors:Origins"] ?? "http://localhost:5173")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
        .WithOrigins(corsOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders(Mashil.Api.Endpoints.ToiletEndpoints.TotalCountHeader)));

    // --- OpenAPI ---
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "Mashil API",
            Version = "v1",
            Description = """
                **마실 (Mashil)** — 한국 공중·개방 화장실 데이터 기반 길찾기·평점·댓글 백엔드.

                ### 인증
                - `GET /api/auth/nonce` → IdP 로그인 → `POST /api/auth/oauth/{provider}` 로 마실 토큰 받기 (provider = kakao / google / apple)
                - Access Token 은 30분, `POST /api/auth/refresh` 로 회전 갱신
                - 개발 환경에서는 레거시 `POST /api/auth/register`·`/login` (이메일)도 열려 있다
                - 우상단 **Authorize** 버튼에 `Bearer <token>` 입력 (또는 토큰만 — Swagger UI 가 자동 prefix)
                - `RequireAuthorization` 표시된 endpoint 는 토큰 필수, `Admin` 표시는 `UserProfile.Role = Admin` 만 호출 가능

                ### 좌표/주소 정책
                Toilet 의 `Latitude`/`Longitude`/`Location` 과 `RoadAddress`/`LotAddress` 는 모두 nullable. CSV 임포트가 4-way 분류로 채우고, Geocode 워커가 누락분을 Kakao Local API 로 보충. `CoordinateSource`/`AddressSource` enum 으로 출처 추적.

                ### 길찾기
                현재 백엔드는 거리 계산만 제공 (`/api/toilets/near` 의 `distanceM`). 폴리라인 라우팅은 프런트에서 직선으로 그림 (Kakao Mobility 통합은 옵션).
                """,
            Contact = new OpenApiContact { Name = "Mashil 사이드 프로젝트" },
        });
        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Description = "JWT Authorization 헤더. `/api/auth/login` 응답의 token 값을 그대로 입력 (Bearer prefix 자동).",
            Name = "Authorization",
            In = ParameterLocation.Header,
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
        });
        c.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            [new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" },
            }] = []
        });

        // Mashil.Api XML doc — endpoint Summary/Description, Request/Response record 설명
        var apiXml = Path.Combine(AppContext.BaseDirectory, "Mashil.Api.xml");
        if (File.Exists(apiXml)) c.IncludeXmlComments(apiXml, includeControllerXmlComments: true);
    });

    var app = builder.Build();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    app.UseForwardedHeaders(); // 로그·빈도 제한보다 먼저 — 둘 다 실제 클라이언트 IP 를 봐야 한다
    app.UseMashilSecurityHeaders(); // VM 에서는 Caddy 도 붙이지만 Container Apps 에는 Caddy 가 없다

    // 요청마다 한 줄 (메서드, 경로, 상태, 걸린 시간). ASP.NET 내부 로그는 설정에서 Warning 으로 줄였다
    app.UseSerilogRequestLogging();
    app.UseHeadAsGet(); // /api, /healthz 의 HEAD 는 GET 과 같은 상태·헤더, 본문 없음
    app.UseRouting();   // 적지 않으면 파이프라인 맨 앞에서 돌아 HEAD 인 채로 엔드포인트를 고른다. 위 줄 뒤여야 한다
    app.UseCors();
    app.UseMashilRateLimiting(); // 429 + Retry-After. CORS 뒤라 웹이 429 를 읽을 수 있다
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseMaintenanceWriteBlock(); // 점검 중 일반 사용자 쓰기 503 (OPS-05). 인증 뒤라 관리자는 통과

    // readiness: DB 까지 확인. 블루/그린 전환과 업타임 감시는 이쪽을 본다 (OPS-02)
    app.MapGet("/healthz/ready", async (MashilDbContext db, CancellationToken ct) =>
            await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable))
        .WithTags("Health").ExcludeFromDescription();

    // 지금 떠 있는 것: 배포 이름(CI 가 넣는 MASHIL_RELEASE)과 서버 커밋(이미지 빌드 때 MASHIL_GIT_SHA). 웹 커밋은 /version.json
    app.MapGet("/healthz/version", () => Results.Ok(new
        {
            release = Environment.GetEnvironmentVariable("MASHIL_RELEASE") ?? "local",
            server = Environment.GetEnvironmentVariable("MASHIL_GIT_SHA") ?? "dev",
        }))
        .WithTags("Health").ExcludeFromDescription();

    app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }))
        .WithTags("Health")
        .WithSummary("간단 헬스체크")
        .WithDescription("프로세스/HTTP 파이프라인 살아있는지 확인용. DB 연결까지 검증하지는 않음.");

    app.MapAuthEndpoints();
    app.MapToiletEndpoints();
    app.MapAppEndpoints();
    app.MapAppVersionEndpoints();
    app.MapAppLinkEndpoints();
    app.MapInteractionEndpoints();
    app.MapModerationEndpoints();
    app.MapAdminEndpoints();
    app.MapMeEndpoints();
    app.MapRouteEndpoints();
    app.MapDevKakaoTestEndpoints(); // Development 에서만 매핑됨
    app.MapDevBridgeTestPage();     // Development 에서만 매핑됨 (Flutter 셸 브리지 시험)
    app.MapMashilWeb();             // wwwroot 에 웹 빌드가 있으면 (Container Apps 이미지) 같은 도메인에서 내보낸다

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Mashil.Api terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

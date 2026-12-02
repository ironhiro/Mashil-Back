using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Mashil.Api.Endpoints;
using Mashil.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Mashil.Api.Tests;

/// <summary>
/// 점검 중 쓰기 차단 (OPS-05). DB 없이 설정(App:Status) 값만으로 돌린다:
/// DB 에 닿지 못하면 <see cref="AppStatusProvider"/> 가 설정 값을 쓴다.
/// </summary>
public class MaintenanceWriteBlockTests
{
    private const string AdminHeader = "X-Test-Admin";

    private static async Task<HttpClient> StartAsync(bool maintenance = false, bool readOnly = false, DateTimeOffset? until = null, string? message = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.Configure<AppStatusOptions>(o =>
        {
            o.Maintenance = maintenance;
            o.ReadOnly = readOnly;
            o.Until = until;
            o.Message = message;
        });
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<AppStatusProvider>();

        var app = builder.Build();
        // 인증 대신: 헤더가 있으면 관리자 계정으로 본다
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.ContainsKey(AdminHeader))
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, nameof(UserRole.Admin))], "test"));
            await next(ctx);
        });
        app.UseMaintenanceWriteBlock();
        app.MapGet("/api/toilets/{id:long}", (long id) => Results.Ok(new { id }));
        app.MapMethods("/api/toilets/{id:long}/ratings", ["POST", "PUT", "PATCH", "DELETE"], () => Results.Ok(new { saved = true }));
        app.MapPost("/api/auth/refresh", () => Results.Ok(new { token = "t" }));
        app.MapPut("/api/admin/app-status", () => Results.Ok(new { changed = true }));
        app.MapPost("/webhooks/ping", () => Results.Ok());
        await app.StartAsync();
        return app.GetTestServer().CreateClient();
    }

    private static HttpRequestMessage Write(string method = "POST", string path = "/api/toilets/76/ratings", bool admin = false)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { score = 5 }) };
        if (admin) req.Headers.Add(AdminHeader, "1");
        return req;
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Post_is_503_in_maintenance(string method)
    {
        using var client = await StartAsync(maintenance: true, message: "새벽 점검");
        var res = await client.SendAsync(Write(method));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);

        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("maintenance", body.GetProperty("error").GetString());
        Assert.True(body.GetProperty("maintenance").GetBoolean());
        Assert.False(body.GetProperty("readOnly").GetBoolean());
        Assert.Equal("새벽 점검", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Post_is_503_in_read_only()
    {
        using var client = await StartAsync(readOnly: true);
        var res = await client.SendAsync(Write());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);

        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("maintenance", body.GetProperty("error").GetString());
        Assert.False(body.GetProperty("maintenance").GetBoolean());
        Assert.True(body.GetProperty("readOnly").GetBoolean());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Get_passes_in_maintenance(bool maintenance, bool readOnly)
    {
        using var client = await StartAsync(maintenance, readOnly);
        var res = await client.GetAsync("/api/toilets/76");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Auth_and_admin_paths_are_not_blocked()
    {
        using var client = await StartAsync(maintenance: true, readOnly: true);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Write("POST", "/api/auth/refresh"))).StatusCode);
        // 관리자 경로의 권한 확인은 엔드포인트 몫이다. 여기서는 점검 때문에 막히지 않는 것만 본다
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Write("PUT", "/api/admin/app-status"))).StatusCode);
        // /api 밖은 대상이 아니다
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Write("POST", "/webhooks/ping"))).StatusCode);
    }

    [Fact]
    public async Task Admin_role_is_not_blocked()
    {
        using var client = await StartAsync(maintenance: true);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Write(admin: true))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(Write(admin: false))).StatusCode);
    }

    [Fact]
    public async Task Anonymous_rating_is_blocked()
    {
        // 로그인 없이 기기 키로 남기는 별점도 쓰기다
        using var client = await StartAsync(readOnly: true);
        var req = Write("POST");
        // 형식만 맞으면 되는 테스트용 기기 키 (무작위처럼 보이는 값은 비밀값 검사에 걸린다)
        req.Headers.Add(Mashil.Api.Auth.DeviceKey.Header, "11111111-1111-4111-8111-111111111111");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Retry_after_is_set_when_until_is_in_future()
    {
        using var client = await StartAsync(maintenance: true, until: DateTimeOffset.UtcNow.AddMinutes(10));
        var res = await client.SendAsync(Write());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);

        var seconds = res.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
        Assert.InRange(seconds, 540, 600);
    }

    [Fact]
    public async Task No_retry_after_when_until_is_past()
    {
        using var client = await StartAsync(maintenance: true, until: DateTimeOffset.UtcNow.AddMinutes(-10));
        var res = await client.SendAsync(Write());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Null(res.Headers.RetryAfter);
    }

    [Fact]
    public async Task No_retry_after_when_until_is_not_set()
    {
        using var client = await StartAsync(maintenance: true);
        var res = await client.SendAsync(Write());
        Assert.Null(res.Headers.RetryAfter);
    }

    [Fact]
    public async Task Writes_pass_when_not_in_maintenance()
    {
        using var client = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Write())).StatusCode);
    }
}

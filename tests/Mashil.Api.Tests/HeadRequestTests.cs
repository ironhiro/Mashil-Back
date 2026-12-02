using System.Net;
using System.Net.Sockets;
using System.Text;
using Mashil.Api.Ops;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Mashil.Api.Tests;

/// <summary>GET 엔드포인트에 HEAD 가 404 였다 (QA 2026-12-02, e-backend-05).</summary>
public class HeadRequestTests : IDisposable
{
    private readonly string _webRoot = Directory.CreateTempSubdirectory("mashil-head-").FullName;

    public HeadRequestTests() => File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><title>마실</title>");

    private readonly List<string> _seenByOuter = [];

    public void Dispose() => Directory.Delete(_webRoot, recursive: true);

    private WebApplication Build(bool kestrel = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", WebRootPath = _webRoot });
        if (kestrel) builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        else builder.WebHost.UseTestServer();

        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            await next(ctx);
            _seenByOuter.Add(ctx.Request.Method); // 요청 로그 자리
        });
        app.UseHeadAsGet();
        app.UseRouting(); // Program.cs 와 같은 순서
        app.MapGet("/api/toilets/{id:long}", (long id, HttpContext ctx) =>
        {
            ctx.Response.Headers.ETag = "\"v1\"";
            return Results.Ok(new { id, name = "광화문" });
        });
        app.MapPost("/api/toilets/{id:long}/ratings", () => Results.Ok());
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        app.MapMashilWeb();
        return app;
    }

    private async Task<HttpClient> StartAsync()
    {
        var app = Build();
        await app.StartAsync();
        return app.GetTestServer().CreateClient();
    }

    private static Task<HttpResponseMessage> Head(HttpClient client, string path) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));

    [Fact]
    public async Task Head_on_a_get_endpoint_is_200_with_the_same_headers_and_no_body()
    {
        using var client = await StartAsync();
        var get = await client.GetAsync("/api/toilets/76");
        var head = await Head(client, "/api/toilets/76");

        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(get.Headers.ETag, head.Headers.ETag);
        Assert.Equal(get.Content.Headers.ContentType, head.Content.Headers.ContentType);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.NotEmpty(await get.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Head_on_health_check_is_200()
    {
        using var client = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await Head(client, "/healthz")).StatusCode);
    }

    [Fact]
    public async Task Head_keeps_the_status_of_get()
    {
        using var client = await StartAsync();
        // 없는 경로, 형식이 틀린 id, POST 만 있는 경로는 GET 과 같이 404
        Assert.Equal(HttpStatusCode.NotFound, (await Head(client, "/api/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Head(client, "/api/toilets/abc")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Head(client, "/api/toilets/76/ratings")).StatusCode);
    }

    [Fact]
    public async Task Head_on_web_routes_still_gets_index_html_headers()
    {
        using var client = await StartAsync();
        var res = await Head(client, "/toilets/12");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/html", res.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Outer_middleware_still_sees_head()
    {
        using var client = await StartAsync();
        await Head(client, "/api/toilets/76");
        Assert.Equal(["HEAD"], _seenByOuter);
    }

    [Fact]
    public async Task Other_methods_are_untouched()
    {
        using var client = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/toilets/76/ratings", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/toilets/76")).StatusCode);
        Assert.Equal(["POST", "GET"], _seenByOuter);
    }

    [Fact]
    public async Task Real_server_sends_no_body_bytes_for_head()
    {
        // 실제 서버(Kestrel)에서 HEAD 응답 뒤에 본문이나 청크 끝 표시가 따라오지 않는지 소켓으로 본다
        await using var app = Build(kestrel: true);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var port = new Uri(address).Port;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HEAD /api/toilets/76 HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"));

        using var reader = new StreamReader(stream, Encoding.ASCII);
        var raw = await reader.ReadToEndAsync();

        Assert.StartsWith("HTTP/1.1 200", raw);
        var end = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(end > 0);
        Assert.Equal("", raw[(end + 4)..]);
        Assert.Contains("ETag: \"v1\"", raw);
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Basalt.Tests;

internal sealed class DebuggerHttpsServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;

    private DebuggerHttpsServer(WebApplication app, X509Certificate2 certificate, string resourcePath)
    {
        _app = app;
        _certificate = certificate;
        Url = new Uri(new Uri(app.Urls.Single()), resourcePath);
    }

    internal Uri Url { get; }

    internal static async Task<DebuggerHttpsServer> StartAsync(byte[] source, string resourcePath = "/Calculator.vb")
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Basalt test server", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        app.MapGet(resourcePath, () => Results.Bytes(source, "text/plain"));
        try
        {
            await app.StartAsync().ConfigureAwait(false);
            return new DebuggerHttpsServer(app, certificate, resourcePath);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            certificate.Dispose();
            throw;
        }
    }

    internal HttpClient CreateClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (request, certificate, _, _) =>
            request.RequestUri == Url && certificate?.Thumbprint == _certificate.Thumbprint
    });

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync().ConfigureAwait(false);
        _certificate.Dispose();
    }
}

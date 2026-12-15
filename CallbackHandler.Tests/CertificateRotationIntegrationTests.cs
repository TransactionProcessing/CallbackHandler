#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TransactionProcessing.CertificateDefaults;
using Xunit;

namespace CallbackHandler.Tests;

public class CertificateRotationIntegrationTests
{
    [Fact]
    public async Task KestrelKeepsServingValidCertificateUntilRenewalSucceeds()
    {
        string directory = Directory.CreateTempSubdirectory("callback-tls-").FullName;
        const string password = "test-only-password";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken cancellation = timeout.Token;
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            using X509Certificate2 root = CreateAuthority("CN=Test root", null, now.AddDays(10));
            using X509Certificate2 intermediate = CreateAuthority("CN=Test intermediate", root, now.AddDays(7));
            using X509Certificate2 initial = CreateServerCertificate(intermediate, now.AddMinutes(20));
            using X509Certificate2 renewed = CreateServerCertificate(intermediate, now.AddDays(2));
            string path = Path.Combine(directory, "server.pfx");
            File.WriteAllBytes(path, ExportPfx(initial, intermediate, password));

            var failures = new ReloadFailureLoggerProvider();
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = directory,
                EnvironmentName = "IntegrationTest"
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceOptions:KestrelOptions:Path"] = path,
                ["ServiceOptions:KestrelOptions:Password"] = password,
                ["ServiceOptions:KestrelOptions:ReloadEnabled"] = "true",
                ["ServiceOptions:KestrelOptions:ReloadBeforeExpiry"] = "01:00:00"
            });
            builder.Logging.AddProvider(failures);
            builder.WebHost.UseKestrel().UseUrls("https://127.0.0.1:0");
            builder.WebHost.ConfigureTransactionProcessingHttps();

            await using WebApplication app = builder.Build();
            app.MapGet("/health", async (HttpContext context) =>
            {
                context.Response.ContentLength = 2;
                await context.Response.WriteAsync("OK");
            });
            await app.StartAsync(cancellation);
            try
            {
                var addresses = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses;
                var address = new Uri(addresses.Single());
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, address.Port, cancellation);
                using var tls = new SslStream(tcp.GetStream());
                await tls.AuthenticateAsClientAsync(ClientOptions(root, intermediate), cancellation);
                Assert.Equal(initial.Thumbprint, tls.RemoteCertificate!.GetCertHashString());
                using var reader = new StreamReader(tls, leaveOpen: true);
                using var writer = new StreamWriter(tls, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                await AssertHealthResponse(reader, writer);

                // Simulate a partially written renewal and wait for the actual reload attempt.
                string replacement = Path.Combine(directory, "replacement.pfx");
                File.WriteAllBytes(replacement, [0x30, 0x01]);
                File.Move(replacement, path, overwrite: true);
                await failures.Failed.Task.WaitAsync(cancellation);
                Assert.Equal(initial.Thumbprint, await GetThumbprint(address.Port, root, intermediate, cancellation));

                File.WriteAllBytes(replacement, ExportPfx(renewed, intermediate, password));
                File.Move(replacement, path, overwrite: true);

                string thumbprint;
                do
                {
                    thumbprint = await GetThumbprint(address.Port, root, intermediate, cancellation);
                    if (thumbprint != renewed.Thumbprint)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation);
                    }
                } while (thumbprint != renewed.Thumbprint);

                // The connection established before rotation continues to serve requests.
                await AssertHealthResponse(reader, writer);
            }
            finally
            {
                await app.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SslClientAuthenticationOptions ClientOptions(X509Certificate2 root, X509Certificate2 intermediate)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        policy.CustomTrustStore.Add(root);
        policy.ExtraStore.Add(intermediate);
        return new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            CertificateChainPolicy = policy,
            AllowTlsResume = false
        };
    }

    private static async Task<string> GetThumbprint(int port, X509Certificate2 root, X509Certificate2 intermediate,
        CancellationToken cancellation)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, cancellation);
        using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(ClientOptions(root, intermediate), cancellation);
        return tls.RemoteCertificate!.GetCertHashString();
    }

    private static async Task AssertHealthResponse(StreamReader reader, StreamWriter writer)
    {
        await writer.WriteAsync("GET /health HTTP/1.1\r\nHost: localhost\r\n\r\n");
        string? status = await reader.ReadLineAsync();
        Assert.StartsWith("HTTP/1.1 200", status);
        while (await reader.ReadLineAsync() is { Length: > 0 }) { }
        char[] body = new char[2];
        Assert.Equal(body.Length, await reader.ReadBlockAsync(body));
        Assert.Equal("OK", new string(body));
    }

    private static X509Certificate2 CreateAuthority(string subject, X509Certificate2? issuer, DateTimeOffset expiry)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is null)
        {
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), expiry);
        }

        using X509Certificate2 certificate = request.Create(issuer, DateTimeOffset.UtcNow.AddHours(-1),
            expiry, RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 issuer, DateTimeOffset expiry)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-5),
            expiry, RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    private static byte[] ExportPfx(X509Certificate2 leaf, X509Certificate2 intermediate, string password)
    {
        using X509Certificate2 publicIntermediate = X509CertificateLoader.LoadCertificate(intermediate.RawData);
        var chain = new X509Certificate2Collection { leaf, publicIntermediate };
        return chain.Export(X509ContentType.Pkcs12, password)!;
    }

    private sealed class ReloadFailureLoggerProvider : ILoggerProvider
    {
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string categoryName) => new ReloadFailureLogger(this, categoryName);
        public void Dispose() { }

        private sealed class ReloadFailureLogger(ReloadFailureLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (category.EndsWith("CertificateDefaults.Internal.CertificateReloadService", StringComparison.Ordinal) &&
                    logLevel == LogLevel.Warning && formatter(state, exception).Contains("reload failed", StringComparison.Ordinal))
                {
                    owner.Failed.TrySetResult();
                }
            }
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Keys;
using DevTunnelSvc.Relay;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class RelayVaultTests
{
    private static readonly string[] SignOnly = ["sign"];
    private static readonly string[] VerifyOnly = ["verify"];

    [TestMethod]
    public void ViewersCanShareTheDashboardButRequirePrivateStorageAndSeparateDedicatedHosts()
    {
        var configuration = new ConfigurationManager { ["TerminalHost"] = "terminal.test" };
        BrowserSites Read() => new(configuration);
        Assert.Contains("DashboardHost", Assert.ThrowsExactly<InvalidOperationException>(Read).Message);
        configuration["DashboardHost"] = "Terminal.Test";
        configuration["PreviewHost"] = "terminal.test";
        configuration["DataDirectory"] = Path.GetTempPath();
        Assert.AreEqual(Read().Dashboard, Read().Site("ssh"));
        configuration["DashboardHost"] = "dashboard.test";
        Assert.Contains("distinct HTTPS hostnames", Assert.ThrowsExactly<InvalidOperationException>(Read).Message);
        configuration["PreviewHost"] = null;
        configuration["DataDirectory"] = "relative";
        Assert.Contains("DataDirectory", Assert.ThrowsExactly<InvalidOperationException>(Read).Message);
        configuration["DataDirectory"] = Path.GetTempPath();
        Assert.ThrowsExactly<RelayError>(() => Read().Site("http"));
        configuration["PreviewHost"] = "https://invalid.test/path";
        Assert.Contains("plain DNS names", Assert.ThrowsExactly<InvalidOperationException>(Read).Message);
        configuration["PreviewHost"] = "browser.test";
        configuration["Imports:assigned:Owner"] = "42";
        configuration["Imports:assigned:Name"] = "assigned";
        Assert.Contains("exact version", Assert.ThrowsExactly<InvalidOperationException>(Read).Message);
        configuration["Imports:assigned:Version"] = Guid.NewGuid().ToString("N");
        configuration["Imports:assigned:Owner"] = "0";
        Assert.ThrowsExactly<InvalidOperationException>(Read);
        configuration["Imports:assigned:Owner"] = "42";
        configuration["Imports:duplicate:Name"] = "assigned";
        configuration["Imports:duplicate:Owner"] = "73";
        configuration["Imports:duplicate:Version"] = Guid.NewGuid().ToString("N");
        Assert.Contains("exactly one owner", Assert.ThrowsExactly<InvalidOperationException>(Read).Message);
        foreach (var url in new[] { null, "http://test.vault.azure.net", "https://example.net", "https://test.vault.azure.net/keys" })
            Assert.Contains("VaultUri", Assert.ThrowsExactly<InvalidOperationException>(() => AzureSshVault.Endpoint(url)).Message);
    }

    private sealed class TestCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("fixture-only", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    [TestMethod]
    public async Task VaultPinsTheCreatedKeyVersionAndRequestsOnlyRsaSha2Signatures()
    {
        using var rsa = RSA.Create(3072);
        var pub = rsa.ExportParameters(false);
        const string origin = "https://test.vault.azure.net";
        var version = Guid.NewGuid().ToString("N");
        var enabled = true;
        var keyType = "RSA";
        var permissions = SignOnly;
        var offline = false;
        var operations = new List<string>();
        async Task<HttpResponseMessage> Reply(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Headers.Authorization is null)
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.ParseAdd("Bearer authorization=\"https://login.microsoftonline.com/test\", resource=\"https://vault.azure.net\"");
                return challenge;
            }
            if (offline) return HttpStub.Json("""{"error":{"message":"private diagnostic"}}""", HttpStatusCode.Forbidden);
            var path = request.RequestUri!.Segments;
            var name = path[2].TrimEnd('/');
            var kid = $"{origin}/keys/{name}/{version}";
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                if (path[^1] == "sign") return Sign(body, kid, request.RequestUri.GetLeftPart(UriPartial.Path));
                Assert.AreEqual("create", path[^1]);
                Assert.StartsWith("terminal-", name);
                Assert.IsTrue(Guid.TryParseExact(name["terminal-".Length..], "N", out _));
                Assert.AreEqual(3072, body.GetProperty("key_size").GetInt32());
                Assert.AreEqual("sign", body.GetProperty("key_ops").EnumerateArray().Single().GetString());
            }
            return HttpStub.Json(JsonSerializer.Serialize(new
            {
                key = new { kid, kty = keyType, n = WebEncoders.Base64UrlEncode(pub.Modulus!), e = "AQAB", key_ops = permissions },
                attributes = new { enabled }
            }));
        }

        HttpResponseMessage Sign(JsonElement body, string kid, string path)
        {
            Assert.AreEqual(kid + "/sign", path);
            var algorithm = body.GetProperty("alg").GetString()!;
            operations.Add(algorithm);
            var hash = WebEncoders.Base64UrlDecode(body.GetProperty("value").GetString()!);
            var signature = rsa.SignHash(hash, algorithm == "RS256" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1);
            return HttpStub.Json(JsonSerializer.Serialize(new { kid, value = WebEncoders.Base64UrlEncode(signature) }));
        }

        using var http = new HttpClient(new HttpStub(Reply));
        var options = new KeyClientOptions { Transport = new HttpClientTransport(http) };
        var vault = new AzureSshVault(new KeyClient(AzureSshVault.Endpoint(origin), new TestCredential(), options));
        var token = CancellationToken.None;
        var generated = await vault.CreateAsync(token);
        Assert.AreEqual(version, generated.Version);
        var imported = new ImportedKey(42, "imported", version);
        CollectionAssert.AreEqual(generated.PublicKey, (await vault.ReadAsync(imported, token)).PublicKey);
        var key = new SshKey(Guid.NewGuid(), "test", generated.Name, generated.Version, generated.PublicKey, false);
        var login = RandomNumberGenerator.GetBytes(64);
        foreach (var bits in new[] { 256, 512 })
        {
            var signed = await vault.SignAsync(key, $"rsa-sha2-{bits}", login, token);
            Assert.IsTrue(rsa.VerifyData(login, signed, bits == 256 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1));
        }
        Assert.IsTrue(operations is ["RS256", "RS512"]);
        var legacy = await Assert.ThrowsExactlyAsync<RelayError>(() => vault.SignAsync(key, "ssh-rsa", login, token));
        Assert.Contains("Unsupported signing", legacy.Message);
        async Task RejectKey()
        {
            var invalid = await Assert.ThrowsExactlyAsync<RelayError>(() => vault.ReadAsync(imported, token));
            Assert.Contains("RSA signing key", invalid.Message);
        }
        keyType = "EC";
        await RejectKey();
        keyType = "RSA";
        permissions = VerifyOnly;
        await RejectKey();
        permissions = SignOnly;
        enabled = false;
        await RejectKey();
        offline = true;
        var error = await Assert.ThrowsExactlyAsync<RelayError>(() => vault.ReadAsync(imported, token));
        Assert.AreEqual(502, error.Status);
        Assert.Contains("managed identity", error.Message);
        Assert.DoesNotContain("private diagnostic", error.Message);
    }
}

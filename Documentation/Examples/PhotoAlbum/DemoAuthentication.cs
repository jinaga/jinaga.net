using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Jinaga;
using Jinaga.Http;

namespace PhotoAlbum;

/// <summary>
/// Signs its own bearer token for a named user, so that the demo needs no identity provider.
/// </summary>
/// <remarks>
/// For this demo only. The client holds the key that the replicator verifies with, so anybody
/// who has it can log in as anybody. A real application gets its token from an identity
/// provider, and configures the replicator with that provider's public key or JWKS endpoint.
/// </remarks>
public class DemoAuthentication(string userName) : IHttpAuthenticationProvider
{
    private static readonly JsonElement Provider = ReadProvider();

    public void SetRequestHeaders(HttpRequestHeaders headers)
    {
        headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
    }

    // Every request carries a fresh token, so a refused one would be refused again.
    public Task<JinagaAuthenticationState> Reauthenticate() =>
        Task.FromResult(JinagaAuthenticationState.NotAuthenticated);

    private string CreateToken()
    {
        var now = DateTimeOffset.UtcNow;
        var header = Encode(new { alg = "HS256", typ = "JWT", kid = Read("key_id") });
        var claims = Encode(new
        {
            iss = Read("issuer"),
            aud = Read("audience"),
            sub = userName,
            name = userName,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(5).ToUnixTimeSeconds()
        });
        var signature = HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Read("key")),
            System.Text.Encoding.UTF8.GetBytes($"{header}.{claims}"));
        return $"{header}.{claims}.{Base64Url.EncodeToString(signature)}";
    }

    private static string Encode(object part) =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(part));

    private static string Read(string property) =>
        Provider.GetProperty(property).GetString()!;

    // The file the replicator mounts, so both sides read the one key.
    private static JsonElement ReadProvider()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "authentication", "demo.provider");
        return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
    }
}

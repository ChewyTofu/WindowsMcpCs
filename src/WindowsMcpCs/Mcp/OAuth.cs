using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace WindowsMcpCs.Mcp;

/// <summary>
/// Minimal OAuth 2.0 Authorization Server for MCP spec compatibility
/// (py infrastructure/oauth.py): RFC 8414 metadata, registration
/// disabled (pre-provisioned clients only), Authorization Code + PKCE
/// (S256 required), loopback redirect URIs only.
/// </summary>
public sealed class OAuthStore
{
    public sealed record Client(string ClientId, string? ClientSecret,
        List<string> RedirectUris);
    public sealed record Code(string Value, string ClientId,
        string RedirectUri, string Challenge, string Method,
        DateTimeOffset ExpiresAt);
    public sealed record Token(string Value, string ClientId,
        DateTimeOffset ExpiresAt);

    public Dictionary<string, Client> Clients { get; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, Code> Codes { get; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, Token> Tokens { get; } =
        new(StringComparer.Ordinal);
    public object Gate { get; } = new();

    public bool ValidateToken(string token)
    {
        lock (Gate)
        {
            if (!Tokens.TryGetValue(token, out var access)) return false;
            if (DateTimeOffset.UtcNow > access.ExpiresAt)
            {
                Tokens.Remove(token);
                return false;
            }
            return true;
        }
    }
}

public sealed class OAuthEndpoints(
    OAuthStore store, string issuer, string? configuredClientId,
    string? configuredClientSecret)
{
    public const int TokenLifetime = 3600;
    public const int CodeLifetime = 300;

    public void RegisterConfiguredClient()
    {
        if (configuredClientId != null)
        {
            lock (store.Gate)
                store.Clients[configuredClientId] = new OAuthStore.Client(
                    configuredClientId, configuredClientSecret, []);
        }
    }

    private static bool EqualsConstantTime(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string TokenUrlSafe(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool VerifyPkce(string verifier, string challenge,
        string method)
    {
        if (verifier.Any(c => c > 0x7F)) return false;
        if (method == "S256")
        {
            var digest = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
            var expected = Convert.ToBase64String(digest)
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return EqualsConstantTime(expected, challenge);
        }
        if (method == "plain")
            return EqualsConstantTime(verifier, challenge);
        return false;
    }

    private static bool IsLoopbackRedirectUri(string redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.Fragment.Length > 0)
            return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(uri.Host, out var ip) &&
               IPAddress.IsLoopback(ip);
    }

    private static async Task Json(HttpContext ctx, int status,
        JsonObject payload)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(
            payload.ToJsonString(ToolResult.CompactJson));
    }

    public async Task Metadata(HttpContext ctx) => await Json(ctx, 200,
        new JsonObject
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = $"{issuer}/oauth/authorize",
            ["token_endpoint"] = $"{issuer}/oauth/token",
            ["response_types_supported"] = new JsonArray("code"),
            ["grant_types_supported"] =
                new JsonArray("authorization_code"),
            ["code_challenge_methods_supported"] = new JsonArray("S256"),
            ["token_endpoint_auth_methods_supported"] =
                new JsonArray("client_secret_post"),
        });

    public async Task Register(HttpContext ctx) => await Json(ctx, 403,
        new JsonObject
        {
            ["error"] = "registration_disabled",
            ["error_description"] =
                "Dynamic OAuth client registration is disabled. " +
                "Configure --oauth-client-id and --oauth-client-secret on the server.",
        });

    public async Task Authorize(HttpContext ctx)
    {
        var query = ctx.Request.Query;
        var clientId = query["client_id"].ToString();
        var redirectUri = query["redirect_uri"].ToString();
        var responseType = query["response_type"].ToString();
        var state = query["state"].ToString();
        var codeChallenge = query["code_challenge"].ToString();
        var codeChallengeMethod =
            query.TryGetValue("code_challenge_method", out var methodValues)
                ? methodValues.ToString()
                : "S256";

        if (responseType != "code")
        {
            await Json(ctx, 400,
                new JsonObject { ["error"] = "unsupported_response_type" });
            return;
        }
        if (codeChallenge.Length == 0)
        {
            await Json(ctx, 400, new JsonObject
            {
                ["error"] = "invalid_request",
                ["error_description"] = "code_challenge required (PKCE)",
            });
            return;
        }
        if (codeChallengeMethod != "S256")
        {
            await Json(ctx, 400, new JsonObject
            {
                ["error"] = "invalid_request",
                ["error_description"] = "code_challenge_method must be S256",
            });
            return;
        }
        if (!IsLoopbackRedirectUri(redirectUri))
        {
            await Json(ctx, 400, new JsonObject
            {
                ["error"] = "invalid_request",
                ["error_description"] =
                    "redirect_uri must be a loopback http(s) URI",
            });
            return;
        }
        if (string.IsNullOrEmpty(configuredClientId) ||
            string.IsNullOrEmpty(configuredClientSecret))
        {
            await Json(ctx, 500, new JsonObject
            {
                ["error"] = "server_error",
                ["error_description"] =
                    "OAuth requires a configured client ID and secret",
            });
            return;
        }
        if (!EqualsConstantTime(clientId, configuredClientId))
        {
            await Json(ctx, 400,
                new JsonObject { ["error"] = "invalid_client" });
            return;
        }

        string code;
        lock (store.Gate)
        {
            var client = store.Clients[clientId];
            if (!client.RedirectUris.Contains(redirectUri))
                client.RedirectUris.Add(redirectUri);
            code = TokenUrlSafe(32);
            store.Codes[code] = new OAuthStore.Code(code, clientId,
                redirectUri, codeChallenge, codeChallengeMethod,
                DateTimeOffset.UtcNow.AddSeconds(CodeLifetime));
        }
        var sep = redirectUri.Contains('?') ? "&" : "?";
        var location = $"{redirectUri}{sep}code={Uri.EscapeDataString(code)}";
        if (state.Length > 0)
            location += $"&state={Uri.EscapeDataString(state)}";
        ctx.Response.StatusCode = 302;
        ctx.Response.Headers.Location = location;
    }

    public async Task Token(HttpContext ctx)
    {
        var body = new Dictionary<string, string?>(StringComparer.Ordinal);
        var contentType = ctx.Request.ContentType ?? "";
        try
        {
            if (contentType.Contains("application/json"))
            {
                var parsed = await JsonNode.ParseAsync(ctx.Request.Body,
                    cancellationToken: ctx.RequestAborted);
                if (parsed is not JsonObject obj)
                {
                    await Json(ctx, 400,
                        new JsonObject { ["error"] = "invalid_request" });
                    return;
                }
                foreach (var (key, value) in obj)
                    body[key] = value is JsonValue v &&
                                v.TryGetValue<string>(out var s)
                        ? s
                        : null;
            }
            else
            {
                var form = await ctx.Request.ReadFormAsync(
                    ctx.RequestAborted);
                foreach (var (key, values) in form)
                    body[key] = values.ToString();
            }
        }
        catch
        {
            await Json(ctx, 400,
                new JsonObject { ["error"] = "invalid_request" });
            return;
        }

        string? Field(string name) =>
            body.TryGetValue(name, out var value) ? value : "";
        var grantType = Field("grant_type");
        var codeValue = Field("code");
        var codeVerifier = Field("code_verifier");
        var clientId = Field("client_id");
        var redirectUri = Field("redirect_uri");
        var providedSecret = Field("client_secret");
        if (grantType == null || codeValue == null ||
            codeVerifier == null || clientId == null ||
            redirectUri == null || providedSecret == null)
        {
            await Json(ctx, 400,
                new JsonObject { ["error"] = "invalid_request" });
            return;
        }
        if (grantType != "authorization_code")
        {
            await Json(ctx, 400,
                new JsonObject { ["error"] = "unsupported_grant_type" });
            return;
        }

        // Authenticate the confidential client before inspecting or
        // consuming authorization codes.
        OAuthStore.Client? client;
        lock (store.Gate) store.Clients.TryGetValue(clientId, out client);
        if (client?.ClientSecret == null)
        {
            await Json(ctx, 401,
                new JsonObject { ["error"] = "invalid_client" });
            return;
        }
        if (providedSecret.Length == 0 ||
            !EqualsConstantTime(providedSecret, client.ClientSecret))
        {
            await Json(ctx, 401,
                new JsonObject { ["error"] = "invalid_client" });
            return;
        }

        string accessToken;
        lock (store.Gate)
        {
            if (!store.Codes.TryGetValue(codeValue, out var authCode))
            {
                // Respond after releasing the lock below via marker.
                accessToken = "";
                ctx.Items["oauth_error"] = ("invalid_grant", "unknown code");
            }
            else if (authCode.ClientId != clientId)
            {
                accessToken = "";
                ctx.Items["oauth_error"] =
                    ("invalid_grant", "client_id mismatch");
            }
            else if (authCode.RedirectUri != redirectUri)
            {
                accessToken = "";
                ctx.Items["oauth_error"] =
                    ("invalid_grant", "redirect_uri mismatch");
            }
            else if (DateTimeOffset.UtcNow > authCode.ExpiresAt)
            {
                store.Codes.Remove(codeValue);
                accessToken = "";
                ctx.Items["oauth_error"] = ("invalid_grant", "code expired");
            }
            else if (!VerifyPkce(codeVerifier, authCode.Challenge,
                         authCode.Method))
            {
                accessToken = "";
                ctx.Items["oauth_error"] =
                    ("invalid_grant", "PKCE verification failed");
            }
            else
            {
                store.Codes.Remove(codeValue); // one-time use
                accessToken = TokenUrlSafe(32);
                store.Tokens[accessToken] = new OAuthStore.Token(
                    accessToken, clientId,
                    DateTimeOffset.UtcNow.AddSeconds(TokenLifetime));
            }
        }
        if (ctx.Items.TryGetValue("oauth_error", out var errorObj) &&
            errorObj is (string error, string description))
        {
            await Json(ctx, 400, new JsonObject
            {
                ["error"] = error,
                ["error_description"] = description,
            });
            return;
        }
        await Json(ctx, 200, new JsonObject
        {
            ["access_token"] = accessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = TokenLifetime,
        });
    }
}

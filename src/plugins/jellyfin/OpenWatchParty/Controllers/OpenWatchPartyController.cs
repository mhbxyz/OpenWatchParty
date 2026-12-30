using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using OpenWatchParty.Plugin.Configuration;

namespace OpenWatchParty.Plugin.Controllers;

/// <summary>
/// Controller for OpenWatchParty plugin endpoints.
/// Provides client script serving and JWT token generation for watch party sessions.
/// </summary>
[ApiController]
[Route("OpenWatchParty")]
public class OpenWatchPartyController : ControllerBase
{
    private readonly ILogger<OpenWatchPartyController> _logger;

    /// <summary>
    /// WebSocket protocol version the issued token authorizes. Kept in sync with
    /// the session server and the JavaScript client; see docs/src/content/docs/technical/protocol.md.
    /// </summary>
    internal const int ProtocolVersion = 1;

    private const string JavaScriptContentType = "text/javascript; charset=utf-8";
    private const string ClientAssetCacheControl = "public, max-age=3600";
    private const string VersionedClientAssetCacheControl = "public, max-age=31536000, immutable";
    private const string StaleClientAssetCacheControl = "no-store";

    internal static readonly IReadOnlySet<string> AllowedClientModules = new HashSet<string>(StringComparer.Ordinal)
    {
        "state.js",
        "utils/time.js",
        "utils/url.js",
        "utils/i18n.js",
        "utils/video.js",
        "utils/misc.js",
        "utils/media.js",
        "utils/log.js",
        "ui/styles.js",
        "ui/indicators.js",
        "ui/toasts.js",
        "ui/cards.js",
        "ui/panel-elements.js",
        "ui/lobby.js",
        "ui/participants.js",
        "ui/leave-confirm.js",
        "ui/room.js",
        "ui/home.js",
        "ui/queue.js",
        "ui/guest-controls.js",
        "ui/render.js",
        "ui/header.js",
        "playback/play.js",
        "playback/bind.js",
        "playback/sync.js",
        "chat/messages.js",
        "chat/emoji-data.js",
        "chat/emoji-picker.js",
        "chat/input.js",
        "ws/send.js",
        "ws/auth.js",
        "ws/validation.js",
        "ws/handlers/room.js",
        "ws/handlers/sync.js",
        "ws/handlers/playback.js",
        "ws/handlers/clock.js",
        "ws/connection.js",
        "app/invite.js",
        "app/queue.js",
        "app/start.js",
        "app/lifecycle.js",
        "app/cleanup.js"
    };

    private static readonly ConcurrentDictionary<string, Lazy<EmbeddedAsset?>> ClientAssetCache =
        new(StringComparer.Ordinal);

    // Rate limiting: max 30 tokens per minute per user (allows for reconnections)
    private const int MaxTokensPerMinute = 30;
    private static readonly TimeProvider RateLimitClock = TimeProvider.System;
    private static readonly TokenRateLimiter TokenRequestLimiter = new(MaxTokensPerMinute, TimeSpan.FromMinutes(1), RateLimitClock);
    private static readonly object RateLimitCleanupLock = new();
    private static long _lastRateLimitCleanup = RateLimitClock.GetTimestamp();
    private static readonly TimeSpan RateLimitCleanupInterval = TimeSpan.FromMinutes(5);

    // Lazy initialization publishes one shared script/ETag pair safely across concurrent requests
    private static readonly Lazy<(string Content, string ETag)> _scriptCache = new(LoadScriptFromResource, LazyThreadSafetyMode.ExecutionAndPublication);

    // Reuse the token handler and HMAC credentials; rebuild credentials when the JWT secret changes
    private static readonly object SigningCredentialsLock = new();
    private static SigningCredentialCache? _signingCredentialCache;
    private static readonly JwtSecurityTokenHandler _tokenHandler = new();

    private sealed record EmbeddedAsset(byte[] Content, string ETag);
    private sealed record SigningCredentialCache(string Secret, SigningCredentials Credentials);

    /// <summary>
    /// Initializes a new instance of the controller with logging support.
    /// </summary>
    /// <param name="logger">The logger instance for this controller.</param>
    public OpenWatchPartyController(ILogger<OpenWatchPartyController> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Loads the client script from embedded resources (thread-safe, called once via Lazy).
    /// </summary>
    private static (string Content, string ETag) LoadScriptFromResource()
    {
        var assembly = typeof(OpenWatchPartyController).Assembly;
        var resourceName = "OpenWatchParty.Plugin.Web.plugin.js";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            throw new InvalidOperationException($"Embedded resource '{resourceName}' not found");
        }
        using var reader = new StreamReader(stream);
        var content = reader.ReadToEnd();
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content));
        var etag = $"\"{Convert.ToBase64String(hash)[..16]}\"";
        return (content, etag);
    }

    /// <summary>
    /// Returns the OpenWatchParty client JavaScript.
    /// Supports ETag caching for efficient client-side caching.
    /// </summary>
    /// <returns>The JavaScript client script.</returns>
    [HttpGet("ClientScript")]
    [Produces("text/javascript")]
    public ActionResult GetClientScript()
    {
        // Get cached script (thread-safe via Lazy<T>)
        var (content, etag) = _scriptCache.Value;

        // Set cache headers (also on 304, so the stored copy keeps the current policy)
        Response.Headers["Cache-Control"] = GetClientAssetCacheControl(Request.Query, ClientAssetVersion.Value);
        Response.Headers["ETag"] = etag;

        // Check If-None-Match header for cache validation
        if (RequestMatchesETag(etag))
        {
            return StatusCode(304); // Not Modified
        }

        return Content(content, "text/javascript");
    }

    /// <summary>
    /// Returns an allow-listed JavaScript module embedded in the plugin assembly.
    /// </summary>
    /// <param name="path">Module path relative to the client root.</param>
    /// <returns>The requested JavaScript module.</returns>
    [HttpGet("Client/{**path}")]
    [AllowAnonymous]
    [Produces(JavaScriptContentType)]
    public ActionResult GetClientModule([FromRoute] string? path)
    {
        if (IsInvalidClientModulePath(path))
        {
            return BadRequest();
        }

        if (!AllowedClientModules.Contains(path!))
        {
            return NotFound();
        }

        var lazyAsset = ClientAssetCache.GetOrAdd(
            path!,
            static modulePath => new Lazy<EmbeddedAsset?>(
                () => LoadClientAsset(modulePath),
                LazyThreadSafetyMode.ExecutionAndPublication));
        var asset = lazyAsset.Value;
        if (asset == null)
        {
            _logger.LogError("Embedded client module {ModulePath} is missing", path);
            return StatusCode(500);
        }

        Response.Headers.CacheControl = GetClientAssetCacheControl(Request.Query, ClientAssetVersion.Value);
        Response.Headers.ETag = asset.ETag;
        Response.Headers.XContentTypeOptions = "nosniff";

        if (RequestMatchesETag(asset.ETag))
        {
            return StatusCode(304);
        }

        return File(asset.Content, JavaScriptContentType);
    }

    private static bool IsInvalidClientModulePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith("/", StringComparison.Ordinal)
            || path.Contains('\\')
            || path.Contains('%')
            || path.Any(char.IsControl))
        {
            return true;
        }

        return path.Split('/').Any(segment => segment.Length == 0 || segment is "." or "..");
    }

    private static EmbeddedAsset? LoadClientAsset(string path)
    {
        var assembly = typeof(OpenWatchPartyController).Assembly;
        var resourceName = "OpenWatchParty.Plugin.Web." + path.Replace('/', '.');
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var content = buffer.ToArray();
        var hash = System.Security.Cryptography.SHA256.HashData(content);
        var etag = $"\"{Convert.ToBase64String(hash)}\"";
        return new EmbeddedAsset(content, etag);
    }

    /// <summary>
    /// URLs carrying the current client hash cannot change content, so browsers may keep
    /// them. A different <c>v</c> comes from a page loaded before an update (or a manual
    /// cache-bust): the current files must not be stored under it. Requests without
    /// <c>v</c> keep the short lifetime.
    /// </summary>
    internal static string GetClientAssetCacheControl(IQueryCollection query, string? currentVersion)
    {
        if (!query.TryGetValue("v", out var requested))
        {
            return ClientAssetCacheControl;
        }

        return currentVersion != null
            && requested.Count == 1
            && string.Equals(requested[0], currentVersion, StringComparison.Ordinal)
            ? VersionedClientAssetCacheControl
            : StaleClientAssetCacheControl;
    }

    private bool RequestMatchesETag(string etag)
    {
        var value = Request.Headers.IfNoneMatch.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Split(',').Any(candidate =>
        {
            var normalized = candidate.Trim();
            if (normalized == "*")
            {
                return true;
            }

            if (normalized.StartsWith("W/", StringComparison.Ordinal))
            {
                normalized = normalized[2..].TrimStart();
            }

            return string.Equals(normalized, etag, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// Returns plugin information including the plugin ID.
    /// Useful for configuration pages to dynamically get the plugin GUID.
    /// </summary>
    /// <returns>Plugin info including ID, name, and version.</returns>
    [HttpGet("Info")]
    [Produces("application/json")]
    public ActionResult GetPluginInfo()
    {
        return Ok(new
        {
            id = Plugin.PluginGuid,
            name = Plugin.Instance?.Name ?? "OpenWatchParty",
            version = Plugin.PluginVersion
        });
    }

    /// <summary>
    /// Removes expired per-user rate limit entries.
    /// Cleanup is throttled to avoid scanning the entries on every token request.
    /// </summary>
    private static void CleanupExpiredRateLimits()
    {
        var now = RateLimitClock.GetTimestamp();
        lock (RateLimitCleanupLock)
        {
            if (RateLimitClock.GetElapsedTime(_lastRateLimitCleanup, now) < RateLimitCleanupInterval)
            {
                return;
            }
            _lastRateLimitCleanup = now;
        }
        TokenRequestLimiter.CleanupExpiredAt(now);
    }

    /// <summary>
    /// Generates a JWT token for the authenticated user to connect to the session server.
    /// Rate limited to 30 tokens per minute per user.
    /// </summary>
    /// <returns>Token response containing the JWT or indication that auth is disabled.</returns>
    /// <response code="200">Returns the token or auth disabled response.</response>
    /// <response code="401">User identity not found in claims.</response>
    /// <response code="429">Rate limit exceeded.</response>
    /// <response code="500">Plugin not configured.</response>
    [HttpGet("Token")]
    [Authorize]
    [Produces("application/json")]
    public ActionResult GetToken()
    {
        // Prune inactive users periodically so the per-user limiter stays bounded over time
        CleanupExpiredRateLimits();

        return GetTokenForConfiguration(Plugin.Instance?.Configuration);
    }

    internal ActionResult GetTokenForConfiguration(PluginConfiguration? config)
    {
        if (config == null)
        {
            return StatusCode(500, new { error = "Plugin not configured" });
        }

        if (!SessionServerUrlValidator.TryNormalize(config.SessionServerUrl, out var sessionServerUrl, out var sessionServerUrlError))
        {
            _logger.LogError("Token issuance is blocked by invalid SessionServerUrl: {ValidationError}", sessionServerUrlError);
            return StatusCode(503, new {
                error = sessionServerUrlError,
                configuration_error = true
            });
        }
        if (sessionServerUrl.Length == 0 && !config.AllowAutoDetectedSessionServer)
        {
            return StatusCode(503, new {
                error = "Automatic same-host session server detection requires explicit opt-in",
                configuration_error = true
            });
        }

        // Get user info from the authenticated context
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                  ?? User.FindFirst("Jellyfin-UserId")?.Value;
        var userName = User.FindFirst(ClaimTypes.Name)?.Value
                    ?? User.Identity?.Name;

        // Validate user claims are present
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized(new { error = "User identity not found in claims" });
        }
        if (string.IsNullOrEmpty(userName))
        {
            userName = "User";  // Fallback for display name only
        }

        var authenticationError = GetAuthenticationConfigurationError(config);
        if (authenticationError != null)
        {
            return StatusCode(503, new {
                error = authenticationError,
                configuration_error = true
            });
        }

        if (string.IsNullOrWhiteSpace(config.JwtSecret)
            && RsaSigningKeyStore.ForPlugin()?.IsActive != true)
        {
            return Ok(new {
                token = (string?)null,
                auth_enabled = false,
                insecure_mode = true,
                user_id = userId,
                user_name = userName,
                session_server_url = sessionServerUrl,
                hide_native_syncplay_button = config.HideNativeSyncPlayButton,
                show_sync_nudge_button = config.ShowSyncNudgeButton,
                appearance_opacity = config.AppearanceOpacity,
                appearance_text_size = config.AppearanceTextSize,
                appearance_preset = config.AppearancePreset,
                invite_ttl_seconds = config.InviteTtlSeconds,
                protocol_version = ProtocolVersion
            });
        }

        // Rate limiting check
        if (!TokenRequestLimiter.TryAcquire(userId))
        {
            _logger.LogWarning("Token rate limit exceeded for user {UserId}", userId);
            return StatusCode(429, new { error = "Rate limit exceeded. Try again later." });
        }

        var token = GenerateJwtToken(userId, userName, config);
        _logger.LogDebug("Generated token for user {UserName} ({UserId})", userName, userId);

        return Ok(new {
            token,
            auth_enabled = true,
            expires_in = config.TokenTtlSeconds,
            user_id = userId,
            user_name = userName,
            session_server_url = sessionServerUrl,
            hide_native_syncplay_button = config.HideNativeSyncPlayButton,
            show_sync_nudge_button = config.ShowSyncNudgeButton,
            appearance_opacity = config.AppearanceOpacity,
            appearance_text_size = config.AppearanceTextSize,
            appearance_preset = config.AppearancePreset,
            invite_ttl_seconds = config.InviteTtlSeconds,
            protocol_version = ProtocolVersion
        });
    }

    internal static bool IsAuthenticationConfigurationBlocked(PluginConfiguration config)
    {
        return GetAuthenticationConfigurationError(config) != null;
    }

    /// <summary>
    /// Whether tokens are signed with the plugin's RSA key: null when its file cannot be read.
    /// </summary>
    internal static bool? IsRsaSigningKeyActive()
    {
        try
        {
            return RsaSigningKeyStore.ForPlugin()?.IsActive == true;
        }
        catch (Exception keyError) when (keyError is System.Text.Json.JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? GetAuthenticationConfigurationError(PluginConfiguration config)
    {
        var rsaKeyActive = IsRsaSigningKeyActive();
        if (rsaKeyActive == null)
        {
            // Signing with the shared secret instead could fail on a server
            // that only trusts the key, so issuance stops until it is fixed.
            return "The RSA signing key file (keys/signing-key.json) cannot be read; restore it or remove it";
        }
        if (rsaKeyActive == true)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(config.JwtSecret))
        {
            return config.AllowInsecureNoAuth ? null : "JWT authentication is not configured";
        }

        return JwtSecretValidator.TryValidate(config.JwtSecret, out var error) ? null : error;
    }

    /// <summary>
    /// How tokens are issued: "jwt" with the RSA signing key or a shared secret,
    /// "insecure" without either. An unusable key or secret is still "jwt"; the
    /// configuration check reports it.
    /// </summary>
    internal static string GetAuthenticationMode(PluginConfiguration config)
    {
        return IsRsaSigningKeyActive() != false || !string.IsNullOrWhiteSpace(config.JwtSecret) ? "jwt" : "insecure";
    }

    /// <summary>
    /// Gets or creates HMAC signing credentials for the current JWT secret.
    /// Credentials are cached and reused until the JWT secret changes.
    /// </summary>
    private static SigningCredentials GetSigningCredentials(string jwtSecret)
    {
        lock (SigningCredentialsLock)
        {
            if (_signingCredentialCache?.Secret == jwtSecret)
            {
                return _signingCredentialCache.Credentials;
            }

            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);
            _signingCredentialCache = new SigningCredentialCache(jwtSecret, credentials);
            return credentials;
        }
    }

    internal static string GenerateJwtToken(string userId, string userName, PluginConfiguration config)
        => GenerateJwtToken(userId, userName, config, RsaSigningKeyStore.ForPlugin());

    internal static string GenerateJwtToken(
        string userId,
        string userName,
        PluginConfiguration config,
        RsaSigningKeyStore? keyStore)
    {
        if (keyStore?.TryLoadActive(out var asymmetricIssuer, out var kid, out var rsa) == true
            && rsa != null)
        {
            using (rsa)
            {
                // A cached signature provider would outlive this RSA instance and fail the next request.
                var key = new RsaSecurityKey(rsa)
                {
                    KeyId = kid,
                    CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
                };
                var credentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
                return BuildToken(userId, userName, asymmetricIssuer, config.JwtAudience, config.TokenTtlSeconds, credentials, kid);
            }
        }
        return BuildToken(
            userId,
            userName,
            config.JwtIssuer,
            config.JwtAudience,
            config.TokenTtlSeconds,
            GetSigningCredentials(config.JwtSecret),
            null);
    }

    internal static string BuildToken(
        string userId,
        string userName,
        string issuer,
        string audience,
        int ttlSeconds,
        SigningCredentials credentials,
        string? kid)
    {

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId),
            new Claim(JwtRegisteredClaimNames.Name, userName),
            new Claim(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };

        // Note: aud and iss are set via constructor parameters only — adding them
        // to the claims array too would produce JSON arrays instead of strings,
        // which breaks deserialization on the Rust session server.
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: DateTime.UtcNow.AddSeconds(ttlSeconds),
            signingCredentials: credentials
        );
        if (kid != null) token.Header[JwtHeaderParameterNames.Kid] = kid;

        // Reuse the shared handler when serializing the token
        return _tokenHandler.WriteToken(token);
    }
}

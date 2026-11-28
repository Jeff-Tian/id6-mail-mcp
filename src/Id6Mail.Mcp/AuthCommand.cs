using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Id6Mail.Mcp;

/// <summary>
/// Terminal login for the device flow. The MCP tools only poll when a tool is called; this
/// command keeps one process alive, honors the server interval (including slow_down), and saves
/// the token so agents never have to drive the polling loop.
/// </summary>
public static class AuthCommand
{
    private static readonly TimeSpan LoginWindow = TimeSpan.FromMinutes(10);
    private const string RequiredScope = "mail.write";

    public static async Task<int> LoginAsync(bool force, CancellationToken cancellationToken = default)
    {
        var settings = new Id6Settings();
        var cache = new TokenCache(settings.CachePath);

        if (force || CachedTokenLacksWriteScope(settings, cache))
        {
            if (File.Exists(settings.CachePath))
            {
                File.Delete(settings.CachePath);
            }
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var auth = new DeviceFlowAuth(http, settings, cache, NullLogger<DeviceFlowAuth>.Instance);
        var deadline = DateTimeOffset.UtcNow.Add(LoginWindow);
        string? lastCode = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var token = await auth.GetAccessTokenAsync(cancellationToken);
                Console.WriteLine($"Logged in. Token cached at {settings.CachePath}");
                var scope = ReadScope(token);
                Console.WriteLine(scope is null ? "Scope: (opaque token)" : $"Scope: {scope}");
                return 0;
            }
            catch (LoginRequiredException ex)
            {
                var pending = ex.Pending;
                if (pending.UserCode != lastCode)
                {
                    lastCode = pending.UserCode;
                    Console.WriteLine($"Open: {pending.VerificationUriComplete ?? pending.VerificationUri}");
                    Console.WriteLine($"Code: {pending.UserCode}");
                    Console.WriteLine("Waiting for authorization...");
                }

                var remaining = pending.ExpiresAt - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    Console.WriteLine("Code expired; requesting a new one...");
                    continue;
                }

                var wait = TimeSpan.FromSeconds(Math.Max(1, pending.IntervalSeconds) + 1);
                await Task.Delay(wait < remaining ? wait : remaining, cancellationToken);
            }
            catch (DeviceFlowException ex)
            {
                Console.Error.WriteLine($"Authorization failed: {ex.Error}");
                Console.Error.WriteLine("Run `id6-mail-mcp login` again when you are ready.");
                return 1;
            }
        }

        Console.Error.WriteLine("Timed out waiting for authorization.");
        return 1;
    }

    public static int Logout()
    {
        var settings = new Id6Settings();
        if (!File.Exists(settings.CachePath))
        {
            Console.WriteLine("No cached token.");
            return 0;
        }

        File.Delete(settings.CachePath);
        Console.WriteLine($"Removed {settings.CachePath}");
        return 0;
    }

    private static bool CachedTokenLacksWriteScope(Id6Settings settings, TokenCache cache)
    {
        var token = cache.Load().AccessToken;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var scope = ReadScope(token);
        if (scope is null)
        {
            // Opaque/reference token: do not force a login on every run.
            return false;
        }

        return !scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(RequiredScope, StringComparer.Ordinal);
    }

    private static string? ReadScope(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        try
        {
            using var json = JsonDocument.Parse(Convert.FromBase64String(payload));
            return json.RootElement.TryGetProperty("scope", out var scope) ? scope.GetString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

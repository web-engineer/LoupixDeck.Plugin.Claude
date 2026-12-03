using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.Claude.Usage;

/// <summary>
/// Polls the usage endpoint Claude Code itself uses for <c>/usage</c>. It is not a documented API:
/// the response is parsed leniently, a 429 backs the poll off up to half an hour (longer if the
/// server's Retry-After asks for it), and any failure leaves the previous numbers on the key with an
/// error note instead of blanking it. The last numbers and the backoff are saved, so a restart, or a
/// usage key coming back on screen, neither blanks the key nor asks again before the next poll is due.
/// Runs only while a usage key is in demand (see <see cref="DemandGate"/>).
/// </summary>
internal sealed class UsageClient : IDisposable
{
    private const string Endpoint = "https://api.anthropic.com/api/oauth/usage";
    private static readonly TimeSpan BaseInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(30);

    // Upper bound for a server's Retry-After and for any wait read back from saved state (a clock change).
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(6);

    // After the endpoint refused the token: how often the loop looks for a new one in the credentials file.
    private static readonly TimeSpan CredentialsCheckInterval = TimeSpan.FromSeconds(10);

    // The snapshot error for a refused token. Saved with the snapshot, so a restart keeps watching the file.
    internal const string SignInError = "Sign in to Claude Code again";

    // A tap or the Test button within this time of a good response shows that response instead of asking again.
    private static readonly TimeSpan MinManualSpacing = TimeSpan.FromSeconds(60);

    private readonly IPluginLogger _logger;
    private readonly Func<string?> _manualToken;
    private readonly string? _statePath;
    private readonly object _saveLock = new();
    private bool _saveFailureLogged;
    private readonly HttpClient _http;
    private readonly object _lock = new();
    private CancellationTokenSource? _loop;
    private TimeSpan _interval = BaseInterval;
    private UsageSnapshot _snapshot = UsageSnapshot.Empty;

    // Set by a 429: no request, polled or manual, goes out before this time.
    private DateTimeOffset? _rateLimitedUntil;

    public event Action? Changed;

    /// <param name="statePath">File that keeps the last numbers and the backoff across restarts; null keeps none.</param>
    public UsageClient(IPluginLogger logger, Func<string?> manualToken, string? statePath = null)
    {
        _logger = logger;
        _manualToken = manualToken;
        _statePath = statePath;
        Restore();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LoupixDeck.Plugin.Claude/0.1 (+https://github.com/web-engineer/LoupixDeck.Plugin.Claude)");
        _http.DefaultRequestHeaders.Add("anthropic-beta", "oauth-2025-04-20");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public UsageSnapshot Snapshot { get { lock (_lock) return _snapshot; } }

    public bool IsRunning { get { lock (_lock) return _loop is not null; } }

    public void Start()
    {
        lock (_lock)
        {
            if (_loop is not null) return;
            _loop = new CancellationTokenSource();
            _ = RunAsync(_loop.Token);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? loop;
        lock (_lock)
        {
            loop = _loop;
            _loop = null;
        }

        if (loop is null) return;
        loop.Cancel();
        loop.Dispose();
    }

    /// <summary>
    /// Fetches now, outside the loop's schedule (a tap on the key, or the settings Test button).
    /// While the endpoint has rate limited us it returns the current snapshot without asking again.
    /// </summary>
    public Task<UsageSnapshot> RefreshAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.Now;
        lock (_lock)
        {
            if (_rateLimitedUntil > now) return Task.FromResult(_snapshot);
            if (_snapshot is { Error: null, FetchedAt: { } last } && now - last < MinManualSpacing && now >= last)
                return Task.FromResult(_snapshot);
        }

        return FetchAsync(ct);
    }

    /// <summary>When the endpoint may be asked again, or null when it has not rate limited us.</summary>
    public DateTimeOffset? RateLimitedUntil { get { lock (_lock) return _rateLimitedUntil; } }

    /// <summary>
    /// After the settings changed (a new token, say): makes the next poll due now when the last lookup
    /// failed, unless the endpoint has rate limited us. A good last lookup keeps its schedule, so saving
    /// settings, or the settings Test button (which saves first), does not add requests.
    /// </summary>
    public void MarkDue()
    {
        lock (_lock)
        {
            if (_snapshot.Error is null || _rateLimitedUntil > DateTimeOffset.Now) return;
            _snapshot = _snapshot with { FetchedAt = null };
        }
    }

    /// <summary>
    /// Makes the next poll due now when Claude Code rewrote the credentials file (it signed in or refreshed
    /// the token) after the request that was refused. A rate limit still holds the poll back.
    /// </summary>
    private void MarkDueIfCredentialsChanged()
    {
        var written = CredentialsWriteTime();
        lock (_lock)
        {
            if (written is not { } w || _snapshot is not { Error: SignInError, FetchedAt: { } refusedAt }
                || w <= refusedAt.UtcDateTime) return;
            _snapshot = _snapshot with { FetchedAt = null };
        }

        _logger.Info("Claude Code credentials changed; asking for usage again");
    }

    /// <summary>
    /// How long until the next poll: one interval after the last request (at once if there was none),
    /// and not before a rate limit ends.
    /// </summary>
    private TimeSpan TimeUntilDue(DateTimeOffset now)
    {
        DateTimeOffset due;
        lock (_lock)
        {
            // A request time later than now means the clock went back: poll now rather than stall.
            due = _snapshot.FetchedAt is { } last && last <= now ? last + _interval : now;
            if (_rateLimitedUntil is { } until)
            {
                if (until > now + MaxWait) _rateLimitedUntil = until = now + MaxWait;
                if (until > due) due = until;
            }
        }

        var wait = due - now;
        return wait > MaxWait ? MaxWait : wait;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Checked again after every sleep: a tap may have fetched, or been rate limited, meanwhile.
                var wait = TimeUntilDue(DateTimeOffset.Now);
                if (wait > TimeSpan.Zero)
                {
                    // After a refused token, look for a refreshed one often instead of sleeping the whole interval.
                    bool watching;
                    lock (_lock) watching = _snapshot.Error == SignInError;
                    await Task.Delay(watching && wait > CredentialsCheckInterval ? CredentialsCheckInterval : wait, ct)
                        .ConfigureAwait(false);
                    if (watching) MarkDueIfCredentialsChanged();
                    continue;
                }

                await FetchAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error("Usage poll loop stopped", ex);
        }
    }

    private async Task<UsageSnapshot> FetchAsync(CancellationToken ct)
    {
        var previous = Snapshot;
        UsageSnapshot next;
        try
        {
            var (token, source) = CredentialSource.Resolve(_manualToken());
            if (token is null)
            {
                next = previous with { Error = source, FetchedAt = DateTimeOffset.Now };
            }
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var sentAt = DateTimeOffset.Now;
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var now = DateTimeOffset.Now;
                    var retryAfter = RetryAfter(response, now);
                    TimeSpan backoff;
                    lock (_lock)
                    {
                        _interval = _interval * 2 > MaxInterval ? MaxInterval : _interval * 2;
                        backoff = retryAfter > _interval ? retryAfter.Value : _interval;
                        _rateLimitedUntil = now + backoff;
                    }

                    _logger.Warn($"Usage endpoint rate limited (429); next poll in {backoff.TotalMinutes:0} min" +
                                 (retryAfter is { } asked ? $" (Retry-After {asked.TotalMinutes:0} min)" : string.Empty));
                    next = previous with { Error = "Rate limited", FetchedAt = DateTimeOffset.Now };
                }
                else if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    // The server's own reason tells an expired sign-in from a refused endpoint or scope.
                    var reason = ErrorMessage(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                    _logger.Warn($"Usage endpoint refused the token from {source} (HTTP {(int)response.StatusCode})" +
                                 (reason is null ? string.Empty : $": {reason}"));
                    // The send time: a token refreshed while the request ran is newer than this, so it counts.
                    next = previous with { Error = SignInError, FetchedAt = sentAt };
                }
                else if (!response.IsSuccessStatusCode)
                {
                    next = previous with { Error = $"HTTP {(int)response.StatusCode}", FetchedAt = DateTimeOffset.Now };
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    next = Parse(body);
                    lock (_lock)
                    {
                        _interval = BaseInterval;
                        _rateLimitedUntil = null;
                    }
                    if (next.Error is null)
                    {
                        _logger.Info($"Usage via {source}: 5h {Percent(next.FiveHour)} / 7d {Percent(next.SevenDay)}" +
                                     string.Concat(next.ModelWeekly.Select(m => $" / {m.Key} 7d {Percent(m.Value)}")));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            next = previous with { Error = ex is HttpRequestException ? "Offline" : ex.Message, FetchedAt = DateTimeOffset.Now };
        }

        bool changed;
        lock (_lock)
        {
            changed = next != _snapshot;
            _snapshot = next;
        }

        Persist();
        if (changed) Changed?.Invoke();
        return next;
    }

    /// <summary>The credentials file's write time, or null when it cannot be read.</summary>
    private static DateTime? CredentialsWriteTime()
    {
        try
        {
            return File.Exists(CredentialSource.CredentialsFile)
                ? File.GetLastWriteTimeUtc(CredentialSource.CredentialsFile)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The <c>error.message</c> of an API error body, shortened; null when there is none.</summary>
    private static string? ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text)
            {
                return text.Length > 200 ? text[..200] + "…" : text;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>The server's Retry-After (seconds or a date), capped at <see cref="MaxWait"/>; null when absent.</summary>
    private static TimeSpan? RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - now : null);
        if (wait is not { } w || w <= TimeSpan.Zero) return null;
        return w > MaxWait ? MaxWait : w;
    }

    // ---- saved state ----

    /// <summary>What survives a restart: the last snapshot and the backoff.</summary>
    internal sealed record SavedState(
        UsageWindow? FiveHour,
        UsageWindow? SevenDay,
        Dictionary<string, UsageWindow>? ModelWeekly,
        DateTimeOffset? FetchedAt,
        string? Error,
        double IntervalMinutes,
        DateTimeOffset? RateLimitedUntil);

    private void Persist()
    {
        if (_statePath is null) return;

        // Copied and written under one lock, so of two requests finishing together the newer state is
        // written last. Written whole and swapped in, so a crash never leaves half a file.
        lock (_saveLock)
        {
            SavedState state;
            lock (_lock)
            {
                state = new SavedState(_snapshot.FiveHour, _snapshot.SevenDay,
                    new Dictionary<string, UsageWindow>(_snapshot.ModelWeekly, StringComparer.OrdinalIgnoreCase),
                    _snapshot.FetchedAt, _snapshot.Error, _interval.TotalMinutes, _rateLimitedUntil);
            }

            try
            {
                var tmp = _statePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state));
                File.Move(tmp, _statePath, overwrite: true);
            }
            catch (Exception ex)
            {
                if (!_saveFailureLogged) _logger.Warn($"Could not save the usage state: {ex.Message}");
                _saveFailureLogged = true;
            }
        }
    }

    private void Restore()
    {
        if (_statePath is null || !File.Exists(_statePath)) return;

        try
        {
            var json = File.ReadAllText(_statePath);
            if (string.IsNullOrWhiteSpace(json) || JsonSerializer.Deserialize<SavedState>(json) is not { } state) return;

            var interval = TimeSpan.FromMinutes(state.IntervalMinutes);
            _interval = interval < BaseInterval ? BaseInterval : interval > MaxInterval ? MaxInterval : interval;

            var now = DateTimeOffset.Now;
            _rateLimitedUntil = state.RateLimitedUntil > now + MaxWait ? now + MaxWait : state.RateLimitedUntil;

            // A request time in the future (a clock change) would hold the first poll back: treat it as now.
            var fetchedAt = state.FetchedAt > now ? now : state.FetchedAt;

            // A window that has reset since says nothing about now.
            UsageWindow? Current(UsageWindow? w) => w?.ResetsAt is { } at && at <= now ? null : w;
            var modelWeekly = new Dictionary<string, UsageWindow>(StringComparer.OrdinalIgnoreCase);
            foreach (var (model, window) in state.ModelWeekly ?? [])
            {
                if (Current(window) is { } current) modelWeekly[model] = current;
            }

            _snapshot = new UsageSnapshot(Current(state.FiveHour), Current(state.SevenDay), fetchedAt, state.Error)
            {
                ModelWeekly = modelWeekly,
            };
        }
        catch (Exception ex)
        {
            // Never fatal: a damaged file only costs the saved numbers.
            _logger.Warn($"Ignoring the saved usage state: {ex.Message}");
        }
    }

    private static string Percent(UsageWindow? w) => w is null ? "?" : $"{w.Utilization:0}%";

    /// <summary>
    /// Reads <c>five_hour</c> / <c>seven_day</c> → <c>utilization</c>, <c>resets_at</c>, and the model-scoped
    /// weekly entries of <c>limits</c>. Anything missing is simply absent.
    /// </summary>
    internal static UsageSnapshot Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var five = Window(root, "five_hour");
            var seven = Window(root, "seven_day");
            if (five is null && seven is null) return new UsageSnapshot(null, null, DateTimeOffset.Now, "Unexpected response");
            return new UsageSnapshot(five, seven, DateTimeOffset.Now, null) { ModelWeekly = ModelWeekly(root) };
        }
        catch (JsonException)
        {
            return new UsageSnapshot(null, null, DateTimeOffset.Now, "Unexpected response");
        }
    }

    /// <summary>
    /// <c>limits</c> entries of kind <c>weekly_scoped</c> with a model scope:
    /// <c>{"kind":"weekly_scoped","percent":67,"resets_at":"…","scope":{"model":{"display_name":"Fable"}}}</c>.
    /// </summary>
    private static Dictionary<string, UsageWindow> ModelWeekly(JsonElement root)
    {
        var result = new Dictionary<string, UsageWindow>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("limits", out var limits) || limits.ValueKind != JsonValueKind.Array) return result;

        foreach (var limit in limits.EnumerateArray())
        {
            if (limit.ValueKind != JsonValueKind.Object
                || !limit.TryGetProperty("kind", out var kind) || kind.GetString() != "weekly_scoped"
                || !limit.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Object
                || !scope.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object
                || !model.TryGetProperty("display_name", out var name) || name.GetString() is not { Length: > 0 } modelName
                || !limit.TryGetProperty("percent", out var percent) || percent.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            result[modelName] = new UsageWindow(Math.Clamp(percent.GetDouble(), 0, 100), ResetsAt(limit));
        }

        return result;
    }

    private static DateTimeOffset? ResetsAt(JsonElement w)
    {
        if (!w.TryGetProperty("resets_at", out var r)) return null;
        if (r.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return at;
        if (r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var epoch)) return epoch > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(epoch) : DateTimeOffset.FromUnixTimeSeconds(epoch);
        return null;
    }

    private static UsageWindow? Window(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        if (!w.TryGetProperty("utilization", out var u)) return null;

        double pct;
        if (u.ValueKind == JsonValueKind.Number) pct = u.GetDouble();
        else if (u.ValueKind == JsonValueKind.String && double.TryParse(u.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) pct = parsed;
        else return null;

        return new UsageWindow(Math.Clamp(pct, 0, 100), ResetsAt(w));
    }

    public void Dispose()
    {
        Stop();
        _http.Dispose();
    }
}

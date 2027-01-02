using Incursa.OpenAI.Codex;
using Incursa.Codex.Telegram.Models;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Services;

/// <summary>
/// Reads account-level Codex usage windows from the local Codex app-server.
/// </summary>
internal interface ICodexAccountUsageService
{
    /// <summary>
    /// Gets the latest account usage snapshot reported by Codex.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the app-server query.</param>
    /// <returns>Current Codex rate-limit usage.</returns>
    Task<CodexAccountUsageVm> GetUsageAsync(CancellationToken cancellationToken);

    CodexAccountUsageVm? LastReading => null;
}

/// <summary>
/// Reads Codex account usage windows through the typed Codex SDK.
/// </summary>
internal sealed class CodexAccountUsageService : ICodexAccountUsageService
{
    private readonly CodexClientOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CodexAccountUsageHistoryStore? _historyStore;
    private readonly Lock _gate = new();
    private Task<CodexAccountUsageVm>? _sample;
    private CodexAccountUsageVm? _lastReading;
    public CodexAccountUsageVm? LastReading => Volatile.Read(ref _lastReading);
    private readonly Func<CancellationToken, Task<CodexAccountRateLimitsResult>> _readLimits;

    /// <summary>
    /// Initializes a new instance of the <see cref="CodexAccountUsageService"/> class.
    /// </summary>
    /// <param name="options">Codex client options used by the SDK client.</param>
    /// <param name="timeProvider">Clock used to stamp returned snapshots.</param>
    /// <param name="historyStore">Optional bounded store for chart samples.</param>
    public CodexAccountUsageService(
        IOptions<CodexClientOptions> options,
        TimeProvider timeProvider,
        CodexAccountUsageHistoryStore? historyStore = null)
    {
        _options = options.Value;
        _timeProvider = timeProvider;
        _historyStore = historyStore;
        _readLimits = ReadLimitsAsync;
    }

    internal CodexAccountUsageService(Func<CancellationToken, Task<CodexAccountRateLimitsResult>> readLimits)
        : this(Microsoft.Extensions.Options.Options.Create(new CodexClientOptions()), TimeProvider.System)
        => _readLimits = readLimits;

    private async Task<CodexAccountRateLimitsResult> ReadLimitsAsync(CancellationToken token)
    {
        await using CodexClient client = new(_options);
        return await client.GetAccountRateLimitsAsync(token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<CodexAccountUsageVm> GetUsageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            // A short control-reply timeout must not cancel the shared sampler.
            if (_sample is null || _sample.IsFaulted || _sample.IsCanceled
                || (_sample.IsCompletedSuccessfully && (_sample.Result.RateLimits.Count == 0
                    || _timeProvider.GetUtcNow() - _sample.Result.RetrievedAtUtc >= TimeSpan.FromSeconds(30))))
            {
                _sample = SampleAsync();
                _ = _sample.ContinueWith(static task => _ = task.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }

            return _sample.WaitAsync(cancellationToken);
        }
    }

    private async Task<CodexAccountUsageVm> SampleAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(12));
        CancellationToken cancellationToken = timeout.Token;
        CodexAccountRateLimitsResult result = await _readLimits(cancellationToken).ConfigureAwait(false);
        CodexAccountUsageVm usage = ToUsageVm(result, _timeProvider.GetUtcNow());
        Volatile.Write(ref _lastReading, usage);
        if (_historyStore is null)
        {
            return usage;
        }

        try
        {
            return usage with
            {
                History = await _historyStore.AppendAsync(usage, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (IOException)
        {
            return usage;
        }
        catch (UnauthorizedAccessException)
        {
            return usage;
        }
    }

    /// <summary>
    /// Converts the SDK account rate-limit result into Telegram view models.
    /// </summary>
    /// <param name="result">SDK account rate-limit result.</param>
    /// <param name="retrievedAtUtc">UTC time when the result was retrieved.</param>
    /// <returns>Parsed account usage snapshot.</returns>
    internal static CodexAccountUsageVm ToUsageVm(CodexAccountRateLimitsResult result, DateTimeOffset retrievedAtUtc)
        => new(
            retrievedAtUtc.ToUniversalTime(),
            result.RateLimits.Select(ToRateLimitSnapshotVm).ToArray());

    private static CodexRateLimitSnapshotVm ToRateLimitSnapshotVm(CodexRateLimitSnapshot snapshot)
        => new(
            snapshot.LimitId,
            snapshot.LimitName,
            FormatPlanType(snapshot.PlanType),
            snapshot.RateLimitReachedType,
            ToRateLimitWindowVm(snapshot.Primary),
            ToRateLimitWindowVm(snapshot.Secondary));

    private static string? FormatPlanType(CodexPlanType planType)
        => planType switch
        {
            CodexPlanType.Free => "free",
            CodexPlanType.Go => "go",
            CodexPlanType.Plus => "plus",
            CodexPlanType.Pro => "pro",
            CodexPlanType.Prolite => "prolite",
            CodexPlanType.Team => "team",
            CodexPlanType.SelfServeBusinessUsageBased => "self_serve_business_usage_based",
            CodexPlanType.Business => "business",
            CodexPlanType.EnterpriseCbpUsageBased => "enterprise_cbp_usage_based",
            CodexPlanType.Enterprise => "enterprise",
            CodexPlanType.Edu => "edu",
            _ => null,
        };

    private static CodexRateLimitWindowVm? ToRateLimitWindowVm(CodexRateLimitWindow? window)
        => window is null
            ? null
            : new CodexRateLimitWindowVm(
                Math.Clamp(window.UsedPercent, 0, 100),
                window.ResetsAt?.ToUniversalTime(),
                window.WindowDurationMinutes);
}

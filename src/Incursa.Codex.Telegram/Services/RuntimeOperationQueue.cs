using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Incursa.Codex.Telegram.Services;

// Keep polling during downloads and interactive browser sign-in. Never build up
// a backlog of privileged operations that could run after the operator leaves.
internal sealed class RuntimeOperationQueue(ILogger<RuntimeOperationQueue> logger) : BackgroundService
{
    private readonly Channel<Func<CancellationToken, Task>> _requests = Channel.CreateBounded<Func<CancellationToken, Task>>(1);
    private int _busy;

    public bool TryStart(Func<CancellationToken, Task> work)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return false;
        }

        if (_requests.Writer.TryWrite(work))
        {
            return true;
        }

        Volatile.Write(ref _busy, 0);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var operation in _requests.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await operation(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                logger.LogWarning("CLI operation or delivery failed. Check /runtime status before retrying.");
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }
    }
}

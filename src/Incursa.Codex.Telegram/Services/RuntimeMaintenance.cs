using Incursa.Codex.Telegram.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Incursa.Codex.Telegram.Services;

internal sealed class RuntimeMaintenance(RuntimeSetup setup, IOptions<TelegramBotOptions> options, TimeProvider clock)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled || !options.Value.CheckCliUpdatesDaily)
        {
            return;
        }

        using PeriodicTimer timer = new(TimeSpan.FromDays(1), clock);
        do
        {
            await setup.CheckStableAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

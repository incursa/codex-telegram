using Incursa.Codex.Telegram.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types;

namespace Incursa.Codex.Telegram.Configuration;

internal enum TelegramProfileAction
{
    None,
    Preview,
    Apply,
}

internal enum TelegramMenuChoice
{
    Keep,
    Commands,
    MiniApp,
}

internal sealed class TelegramProfileOptions
{
    public bool SyncOnStartup { get; set; }
    public bool ManageCommands { get; set; } = true;
    public TelegramMenuChoice MenuButton { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? ShortDescription { get; set; }
    public string? ProfilePhotoPath { get; set; }
}

// The service runs once. The CLI uses the same plan before any hosted service
// starts, so a manual sync never opens a second Telegram polling connection.
internal sealed class TelegramProfileSync(
    ITelegramProfileSetupClient client,
    IOptions<TelegramProfileOptions> profile,
    IOptions<TelegramBotOptions> bot,
    IOptions<CodexTelegramOptions> host,
    IOptions<TelegramMiniAppOptions> miniApp) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (bot.Value.Enabled && profile.Value.SyncOnStartup)
        {
            await RunAsync(TelegramProfileAction.Apply, Console.Error, stoppingToken, startup: true).ConfigureAwait(false);
        }
    }

    internal async Task<int> RunAsync(
        TelegramProfileAction action, TextWriter output, CancellationToken cancellationToken, bool startup = false)
    {
        if (action == TelegramProfileAction.None)
        {
            return 0;
        }

        TelegramProfileOptions settings = profile.Value;
        static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        string? name = Optional(settings.Name);
        string? description = Optional(settings.Description);
        string? about = Optional(settings.ShortDescription);
        // Uploading the same photo at every restart would create duplicate photos.
        string? photo = startup ? null : Optional(settings.ProfilePhotoPath);
        if (name?.Length > 64 || description?.Length > 512 || about?.Length > 120)
        {
            output.WriteLine("Telegram profile text exceeds the name (64), description (512) or short description (120) limit.");
            return 2;
        }

        if (photo is not null && (!Path.IsPathFullyQualified(photo) || !File.Exists(photo)))
        {
            output.WriteLine("TelegramProfile:ProfilePhotoPath must be an absolute path to an existing file.");
            return 2;
        }

        MenuButton? menu = null;
        switch (settings.MenuButton)
        {
            case TelegramMenuChoice.Keep:
                break;
            case TelegramMenuChoice.Commands:
                menu = new MenuButtonCommands();
                break;
            case TelegramMenuChoice.MiniApp:
                if (!miniApp.Value.Enabled || !Uri.TryCreate(miniApp.Value.PublicUrl, UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 || url.Host.Length == 0)
                {
                    output.WriteLine("The Mini App button requires TelegramMiniApp:Enabled and a public HTTPS TelegramMiniApp:PublicUrl.");
                    return 2;
                }

                menu = new MenuButtonWebApp { Text = "Open Codex", WebApp = new WebAppInfo(url.AbsoluteUri) };
                break;
            default:
                output.WriteLine("Choose Keep, Commands or MiniApp for TelegramProfile:MenuButton.");
                return 2;
        }

        TelegramProfileSetupOptions plan = new()
        {
            Commands = TelegramCommandCatalog.CreateDefaultCommands(host.Value.Mode),
            CommandsOwnership = settings.ManageCommands ? TelegramSetupOwnership.AppManaged : TelegramSetupOwnership.Manual,
            MenuButton = menu,
            MenuButtonOwnership = menu is null ? TelegramSetupOwnership.Manual : TelegramSetupOwnership.AppManaged,
            Name = name,
            Description = description,
            ShortDescription = about,
            ProfilePhotoPath = photo,
        };
        if (action == TelegramProfileAction.Preview)
        {
            output.WriteLine($"Offline preview for {host.Value.Mode}. No Telegram changes.");
            output.WriteLine(settings.ManageCommands
                ? "Commands: " + string.Join(" ", plan.Commands.Select(command => "/" + command.Command))
                : "Commands: Keep");
            output.WriteLine($"Menu button: {settings.MenuButton}");
            output.WriteLine($"Name: {Policy(name)}. Description: {Policy(description)}. About: {Policy(about)}. Photo: {Policy(photo)}.");
            return 0;
        }

        if (!TelegramBotToken.TryNormalize(bot.Value.Token, out string token, out string error))
        {
            output.WriteLine(error);
            return 2;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            TelegramProfileSetupResult result = await TelegramProfileSetup.ApplyAsync(client, token, plan, deadline.Token).ConfigureAwait(false);
            foreach (var operation in result.Operations)
            {
                // Raw API errors may contain request URLs, profile text or file paths.
                output.WriteLine($"Telegram profile {operation.Operation}: {operation.Status}");
            }

            return result.HasFailures ? 1 : 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            output.WriteLine("Telegram profile sync timed out. Some settings may have been applied.");
            return 1;
        }
    }

    private static string Policy(string? value) => value is null ? "Keep" : "Set";
}

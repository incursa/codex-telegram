---
title: "Getting Started"
---

# Getting Started

This is the operator guide for a fresh install of `Incursa.Codex.Telegram`.
It is intentionally detailed. If you are new to the repo, read it straight through once before you start changing settings.

The flow is:

1. Create a Telegram bot with BotFather.
2. Start the app once so you can discover your Telegram IDs.
3. Add your user ID to the allowlist.
4. Configure Codex, workspaces, and optional OpenAI transcription.
5. Start the bot in private chat first.
6. Add group and forum-topic support only after the private flow works.

If voice transcription was not configured in the CLI wizard, send `/setup openai-key` from the allowlisted private chat and follow the one-message prompt. The key message is deleted before local save; use `/setup cancel` to abort.

After that first setup succeeds, use [usage.md](usage.md) for the normal day-to-day operator workflow.

## Choose A Workspace Mode

`CodexTelegram:Mode` is independent of the Telegram chat type and output presentation mode:

| Value | Use it for | Configuration |
| --- | --- | --- |
| `GeneralPurpose` | One personal bot that can browse and select among several local repositories. This is the default. | `CodexTelegram:Workspace:WorkspaceRoots` and, preferably, an explicit `CodexTelegram:Context:WorkingDirectory`. |
| `Repository` | A dedicated bot instance constrained to one repository. | `CodexTelegram:RepositoryRoot`; `CodexTelegram:RepositoryDisplayLabel` is optional. |

In `Repository` mode, treat `RepositoryRoot` as the source of truth for the instance's project boundary. Do not rely on the process current directory as an implicit repository. In either mode, configure a separate `CodexTelegram:Workspace:DataRoot` for each running instance.

## What This App Does

`Incursa.Codex.Telegram` is a console host for a local Codex installation.

It can:

1. Accept Telegram messages from allowlisted users and optional allowlisted chats.
2. Create and select Codex sessions.
3. Route plain text, attachments, and voice notes into the active session.
4. Keep per-conversation session state so a private chat, trusted group root, or forum topic can continue independently.
5. Stream and queue Codex session updates back to Telegram.

It does not:

1. Bundle the `codex` executable.
2. Bundle Telegram credentials.
3. Bundle an OpenAI API key.
4. Bundle optional audio tools such as `ffmpeg`.
5. Remove the need for a local machine where the bot will run.

## Optional Telegram Mini App Preview

The host includes a disabled-by-default Mini App companion surface. It opens directly on the session selected in that Telegram conversation and is a settings/live-status panel for that session: session identity, observed activity, goal, model/thinking settings, account quota usage, and shared global instructions. There is no prompt composer or alternate conversation workflow; prompts and approvals remain in Telegram. Review, worker, handoff, and fleet surfaces remain secondary capabilities documented in the staged [supervision workspace roadmap](mini-app-roadmap.md).

To try it locally, add the following to `appsettings.Local.json` or user secrets:

```json
{
  "TelegramMiniApp": {
    "Enabled": true,
    "ListenUrl": "http://127.0.0.1:5287",
    "PublicUrl": "https://your-https-host.example/",
    "InitDataMaxAgeSeconds": 900,
    "BrowserPairingEnabled": false,
    "BrowserPairingLifetimeMinutes": 10,
    "BrowserSessionLifetimeHours": 12
  }
}
```

Telegram requires the Mini App URL to be HTTPS and reachable from the Telegram client. For a real Telegram test, put the local listener behind an operator-controlled HTTPS reverse proxy or Cloudflare Tunnel, then configure that URL as the bot's menu button through BotFather. A temporary Cloudflare test can use `cloudflared tunnel --url http://127.0.0.1:5287`; use a named tunnel and stable hostname for ongoing operation. Keep `TelegramBot:AllowedUserIds` populated; the Mini App validates Telegram's signed initialization data and applies the same user allowlist. `PublicUrl` is recorded for operator setup and is not a credential.

Telegram can present the same Mini App in different webview modes depending on how it was launched. The bot profile's Main Mini App and the chat menu button are separate Telegram launch paths, so one may appear full-height while another initially appears compact. The dashboard handles compact, full-height, and true fullscreen presentation: it expands to the maximum available height when Telegram permits it, respects dynamic and content safe areas, and exposes a `Fullscreen` action when the Telegram client supports true fullscreen. The `Webview` badge shows the current presentation (`Compact`, `Full height`, or `Full screen`).

The current Mini App exposes bounded session settings actions. Renaming, goal changes, and model/thinking changes are authenticated to the conversation's current session; model/thinking changes during an active turn are labeled for the next turn. Global instructions are saved as a shared host profile and are applied at a new session or the next supported safe boundary—saving them never sends a prompt or interrupts work. Use the Telegram chat for creating sessions, changing projects, sending prompts, steering turns, approvals, retries, and cancellation. Failed refreshes show disconnected or stale state; sample data is only available with an explicit `?preview=1` query string. Do not expose the listener beyond the intended HTTPS proxy or tunnel.

To allow the same dashboard in a normal browser, set `BrowserPairingEnabled` to `true`. Open the Mini App URL in that browser, copy its short-lived pairing code, and send `/pair <code>` to the bot in the authorized private Telegram chat. The browser receives a time-limited session without weakening Telegram authorization; use `/pair status` to inspect sessions and `/pair revoke` to revoke all browser sessions for the Telegram user. Pairing is disabled by default.

Each host also has a local worker identity used by task-workspace scheduling. Configure `CodexTelegram:Worker:WorkerId` and `DisplayName` when you want stable operator-facing names; otherwise the host generates and persists an ID in `codex-worker-state.json`. `MaxConcurrentTasks` bounds leases on that worker. Use `/worker status` or the Mini App Workers card to inspect readiness and capacity. Explicitly confirm Drain before maintenance so new task claims stop while current work remains untouched; Resume re-enables claims. The Mini App applies the same local control or authenticated coordinator relay for admitted remote workers.

Task recipes are inspectable, versioned configuration under `CodexTelegram:Recipes`. The built-in recipes are `investigate-tests`, `review-branch`, and `implement-issue`; inspect them with `/recipe list` and `/recipe <id>`. Select one while creating an isolated task, for example `/task new Fix login | main | implement-issue`. The selected recipe's session instructions are applied at Codex session creation and its ID/version/objective are retained with the task. Recipes do not grant authorization or bypass Telegram approvals.

To register several isolated hosts with one self-hosted coordinator, enable `CodexTelegram:Coordinator:Enabled` on the coordinator and provide a private token. On each worker, enable `WorkerRegistrationEnabled`, point `Url` at the coordinator's base HTTPS URL, set `Worker:ControlPlaneUrl` to that worker's private endpoint, and provide the same token. Configure exact `AllowedWorkerIds` on the coordinator when you want explicit worker admission. The coordinator shows fresh worker readiness and lease capacity in the Mini App; its confirmed Drain/Resume controls relay only bounded worker state changes and do not receive Codex credentials or execute tasks on behalf of a worker. In Repository mode, configure the same admitted repository root on the worker, then use `/task remote <workerId> [name] [| baseRef] [| recipeId]` to provision a task there. The worker owns its local worktree, session, lease, and Codex execution. After provisioning, `/send <text>`, normal prompts with bounded attachments, Plan mode, `/steer`, `/stop`, and confirmed `/kill` can use the authenticated relay. Model/reasoning and goal controls use separate authenticated worker operations. Plan mode with attachments is not supported remotely. `/task status` and confirmed `/task release`/`discard` also execute on the worker and return bounded workspace evidence; remote review/file actions remain separate follow-up capabilities.
The Telegram-authenticated Mini App also provides fleet rollout planning when worker updates are enabled. Enter the exact target version, package SHA-256, required capabilities, and selected WorkerIds; then advance one drained, idle worker at a time. The external installer remains responsible for staging into the protected installation, restarting the service, and posting `/api/worker/v1/update/complete`. Paired browsers may inspect rollout state but cannot invoke rollout actions.

Worker updates are staged separately from installation. Configure `CodexTelegram:Updates` only when the package path, target version, SHA-256, staging root, installer token, and required capabilities are known. Drain the worker, wait for its lease count to reach zero, then run `/worker update stage confirm` from the authorized private chat. The command verifies and stages the package plus a last-known-good rollback executable; it never replaces the running binary. The external service installer applies the staged package, verifies version and health, and POSTs the result to `/api/worker/v1/update/complete` using the installer token. Use `/worker update status` to inspect the bounded local evidence and `/worker update rollback confirm` to stage the captured rollback package after a failed health check.

The primary host has a separate, disabled-by-default handoff at `CodexTelegram:HostUpdate`. Debian installs include the root-owned `codex-telegram-updater` service and enable the path watcher; portable/manual installs need an equivalent operator-owned updater. From the authorized private chat, wait for active turns to finish, run `/worker drain confirm`, wait for zero active leases, then use `/update status` and `/update confirm`. The bot records the request and later reports the updater's health or rollback result; it never runs APT, `dpkg`, `systemctl`, or shell commands itself. The helper uses the same package transaction as ordinary `apt upgrade`, so a normal terminal upgrade remains an independent recovery path. See [operations.md](operations.md#host-updates) for the request/state contract.

## Before You Start

Have these ready before you touch the config:

1. A Telegram account.
2. A Telegram bot token from BotFather.
3. A private chat with the bot for capturing your numeric Telegram user ID.
4. Access to a browser on the bot host or an existing CLI account.
5. An OpenAI API key if you want voice-note transcription.
6. `ffmpeg` on `PATH` if you want reliable voice-note support and Telegram audio must be transcoded.
7. At least one directory you want to use as a workspace root.

If you plan to use a group or forum supergroup, also decide whether the bot should be allowed to see plain text messages in that group.

## Create Your Telegram Bot

Use Telegram's official bot management account, `@BotFather`.

Telegram's official docs for bot setup and privacy behavior are here:

1. [Telegram Bot Features](https://core.telegram.org/bots/features)
2. [Telegram Bot API](https://core.telegram.org/bots/api)
3. [Telegram Bot FAQ](https://core.telegram.org/bots/faq)

Follow this sequence:

1. Open a chat with `@BotFather`.
2. Send `/newbot`.
3. Pick a display name.
4. Pick a username that is unique and ends in `bot`.
5. Copy the token BotFather gives you.
6. Keep that token private. Anyone with the token can control the bot.

The wizard can complete [Telegram setup](botfather.md) after you pair. Choose **Private setup** for a new private bot. It turns off group joins, enables group privacy, fills empty public profile fields and installs the command picker and Menu button. For an existing group bot, choose **Commands and Menu only** to keep its profile and group settings. Press Enter to skip remote changes.

If you expect to use the bot in groups or forums, also review:

1. `/setjoingroups` to control whether the bot can be added to groups.
2. `/setprivacy` to control whether the bot can read ordinary group text.

Privacy mode matters most in groups and forum supergroups:

1. Private chats are fine either way.
2. In groups, privacy mode usually limits the bot to commands, mentions, replies, and service messages.
3. If you need the bot to read normal group text, disable privacy or make sure the group setup matches your intended workflow.
4. If you change privacy settings, Telegram may require you to re-add the bot for the change to fully take effect.

## Discover Your Telegram IDs

The app trusts allowlisted users in private chats. Groups and forum topics also need a trusted chat, either from `TelegramBot:AllowedChatIds` or from `/trust` sent in that chat by an allowlisted user.

BotFather gives you the bot token, but it cannot give you your personal Telegram user ID. Most Telegram clients also do not show the numeric user ID directly.

The easiest bootstrap path is the first-run wizard:

1. Start the app with no local settings file beside the executable.
2. Paste the BotFather token when the wizard asks for it.
3. Let the wizard show a random setup code and wait for one private message to the bot.
4. Send that exact setup code to the bot in a private chat.
5. Confirm that the wizard captured and saved your numeric user ID.
6. If you want the bot in a group, add the bot to the group and send `/trust` there from the allowlisted admin account.

The manual fallback is still available:

1. Leave `TelegramBot:AllowedUserIds` empty only long enough to complete the setup-code capture or run `/whoami`.
2. Copy the numeric user ID from the reply.
3. Add that user ID to the allowlist.

Important details:

1. `/whoami` is deliberately reachable before the allowlist exists, so you can discover your ID.
2. Once the allowlist is populated, unauthorized users are ignored.
3. Telegram user IDs are numeric.
4. Telegram chat IDs are numeric too, and group chat IDs are often negative.
5. Forum topics also have a thread ID, which `/whoami` will show when you run it inside the topic.

## Choose a Configuration Method

You can configure the app in four ways.

### 1. `appsettings.Local.json`

This is the simplest path for a single machine.

The file is resolved beside the executable by default. If the executable-local file is missing and the shell's current working directory contains `appsettings.Local.json`, that launch-directory file is used.
The interactive bootstrap menu also writes `appsettings.Local.json` beside the executable, so command-line launches from another directory still use the same local settings.

Use this when:

1. You want one local config file.
2. You do not mind keeping secrets in a machine-local JSON file.
3. You are running the bot from a dedicated app folder.

### 2. The interactive bootstrap menu

If you start the app without `--run` and the terminal is interactive, the app opens a menu.

Use this when:

1. You want the app to create or edit `appsettings.Local.json` for you.
2. You want a guided setup path.
3. You do not want to memorize every config key immediately.

When no local settings file exists yet, the first-run wizard asks you to choose `GeneralPurpose` or `Repository`, validates the repository/workspace and local data root, then validates the Telegram token, captures your admin user ID from a private bot message, optionally stores an OpenAI key for voice notes, and offers the app-owned command/profile setup.

The menu has sections for:

1. Telegram and admin allowlists.
2. OpenAI transcription.
3. Codex runtime, including separate plan-mode thinking defaults.
4. Workspaces.
5. Workspace mode and repository binding.

The Workspaces section is where you tell the bot which local folders are safe for project selection. Use a parent source directory such as `C:\src`, `~/src`, or `/Users/you/src` when most repositories live together; use specific repository paths when you want tighter scope. The local data root is separate and stores the persisted project catalog, conversation bindings, queued prompts, and thread manifests.
The model prompts are picker-based for the common cases, so you can choose a known transcription model, a default Codex model, or a thinking-effort preset without typing blind. When Codex is reachable, the picker uses the live model list and the model's reported effort choices; otherwise it falls back to curated examples. Custom values are still allowed when you need them.

The menu understands `!clear` when a field prompt says it can be cleared.

### Wizard outcomes

Treat the wizard's ending message as an outcome, not as proof that every integration is ready:

| Outcome | Meaning | Next action |
| --- | --- | --- |
| `First-time setup is saved` | The local settings file was written and the normal menu can open. | Review the displayed mode, repository/workspace, Codex executable, and allowlist, then start the bot. |
| Telegram token validated and user ID captured | Telegram answered the token check and the wizard observed the exact setup code in a private message. | Confirm the numeric ID before saving; this is setup evidence, not a full conversation smoke test. |
| Token saved after validation warning | The wizard could not validate the token but you explicitly chose to save it. | Fix connectivity/token configuration and run `/doctor` after starting; do not call setup complete based on this path alone. |
| Automatic user capture timed out or was skipped | No qualifying private setup message was observed. | Enter the numeric ID manually, or run `/whoami` as the documented fallback while the allowlist is empty. |
| Cancelled or unable to write settings | No usable setup file was produced. | Correct the path/permissions and rerun the wizard. |

Retry any failed settings from **Telegram and admins** in the terminal. Choose **Telegram setup** and verify the target username. The wizard checks each setting and reports what changed. See [BotFather setup](botfather.md) for manual alternatives.

### 3. User secrets

Use this during source-based development when you do not want values in plain JSON.

Example:

```powershell
dotnet user-secrets set --project src\Incursa.Codex.Telegram "TelegramBot:Enabled" "true"
dotnet user-secrets set --project src\Incursa.Codex.Telegram "TelegramBot:Token" "<telegram-bot-token>"
dotnet user-secrets set --project src\Incursa.Codex.Telegram "TelegramBot:AllowedUserIds:0" "<your-user-id>"
dotnet user-secrets set --project src\Incursa.Codex.Telegram "OpenAI:ApiKey" "<openai-api-key>"
dotnet user-secrets set --project src\Incursa.Codex.Telegram "CodexTelegram:Workspace:WorkspaceRoots:0" "C:\src"
```

### 4. Environment variables

Use this when you want the bot to run like a service, container, or scheduled process.

The configuration sources are layered in this order:

1. `appsettings.json` defaults.
2. `appsettings.Local.json` beside the executable.
3. User secrets.
4. Environment variables with the `CODEX_TELEGRAM_` prefix.
5. Command-line arguments.

Later sources win.

The direct variables below are compatibility fallbacks. They are consulted only when the corresponding bound setting is empty; they do not override a non-empty value from the layered configuration sources. The app does not merge two values for an allowlist.

The app also has a few direct environment-variable fallbacks for common secrets:

1. `TELEGRAM_BOT_TOKEN`
2. `TELEGRAM_ALLOWED_USER_IDS`
3. `TELEGRAM_ALLOWED_CHAT_IDS`
4. `OPENAI_API_KEY`
5. `CODEX_PATH`

Examples:

```powershell
$env:TELEGRAM_BOT_TOKEN = "<telegram-bot-token>"
$env:TELEGRAM_ALLOWED_USER_IDS = "<your-user-id>"
$env:TELEGRAM_ALLOWED_CHAT_IDS = "-1001234567890"
$env:OPENAI_API_KEY = "<openai-api-key>"
$env:CODEX_PATH = "C:\path\to\codex.exe"
$env:CODEX_TELEGRAM_TelegramBot__Enabled = "true"
$env:CODEX_TELEGRAM_CodexTelegram__Workspace__WorkspaceRoots__0 = "C:\src"
```

If you use the prefixed form, remember that nested keys use double underscores.

## Minimal Config File

If you prefer to edit JSON by hand, this is a good starting point:

1. Copy `appsettings.Local.example.json` to `appsettings.Local.json`.
2. Replace the placeholders with your real values.
3. Keep the real file untracked.

```json
{
  "Codex": {
    "CodexPathOverride": "",
    "PlanMode": {
      "ReasoningEffort": ""
    }
  },
  "TelegramBot": {
    "Enabled": true,
    "Token": "replace-with-your-telegram-bot-token",
    "AllowedUserIds": [
      123456789
    ],
    "AllowedChatIds": [],
    "DefaultWorkingDirectory": "C:\\src\\your-repo",
    "CodexExecutablePath": "",
    "MinAudioDurationSeconds": 1,
    "MaxAudioDurationSeconds": 600
  },
  "OpenAI": {
    "ApiKey": "replace-with-your-openai-api-key",
    "Model": "whisper-1",
    "FfmpegPath": "ffmpeg",
    "RequestTimeoutSeconds": 900
  },
  "CodexTelegram": {
    "InitializeOnStart": true,
    "Mode": "GeneralPurpose",
    "InstanceId": "personal",
    "RepositoryRoot": "",
    "RepositoryDisplayLabel": "",
    "TerminalEventHoldMilliseconds": 3000,
    "Context": {
      "WorkingDirectory": "C:\\src\\your-repo",
      "Sandbox": "workspace-write",
      "ApprovalMode": "on-request",
      "ReasoningEffort": ""
    },
    "Workspace": {
      "WorkspaceRoots": [
        "C:\\src"
      ]
    }
  }
}
```

Configuration behavior:

1. `TelegramBot.Enabled` must be `true` or the bot will not poll Telegram.
2. `TelegramBot.Token` is the BotFather token.
3. `TelegramBot.AllowedUserIds` should contain your numeric Telegram user ID.
4. `TelegramBot.AllowedChatIds` is the config-managed group/forum allowlist. You can also trust a group from Telegram with `/trust` after the admin user is allowlisted.
5. `TelegramBot.DefaultWorkingDirectory` is the fallback working directory for new sessions that do not already have a project selected.
6. `Codex:CodexPathOverride` is the preferred place to point at a local `codex` executable if it is not on `PATH`.
   The app also accepts `TelegramBot:CodexExecutablePath` and `CODEX_PATH` as fallbacks.
7. `OpenAI:ApiKey` is required for voice-note transcription.
8. `OpenAI:Model` defaults to `whisper-1`.
9. `OpenAI:BaseUrl` defaults to `https://api.openai.com/v1/`.
10. `OpenAI:FfmpegPath` defaults to `ffmpeg`.
11. `OpenAI:RequestTimeoutSeconds` defaults to 900 seconds (15 minutes), with a 30-second to 1-hour safety range.
12. `TelegramBot:MinAudioDurationSeconds` and `TelegramBot:MaxAudioDurationSeconds` reject suspiciously short or long Telegram audio before download; the default maximum is 600 seconds (10 minutes).
13. `CodexTelegram:InitializeOnStart` controls whether the Codex gateway initializes during startup. Leave it `true` for normal bot use.
14. `CodexTelegram:TerminalEventHoldMilliseconds` controls how long the bot waits for late turn events after Codex reports completion.
15. `CodexTelegram:Context:WorkingDirectory` is the default Codex working directory.
16. `CodexTelegram:Context:ReasoningEffort` is the default reasoning effort for normal turns.
17. `Codex:PlanMode:ReasoningEffort` is the separate default reasoning effort for plan turns.
18. `CodexTelegram:Workspace:WorkspaceRoots` are the directories users may add as projects.
19. `CodexTelegram:Mode` accepts `GeneralPurpose` or `Repository`; repository mode requires `CodexTelegram:RepositoryRoot`.
20. `CodexTelegram:InstanceId` is an optional instance label used to partition the default local state location. Use an explicit `DataRoot` when state separation matters.
21. `CodexTelegram:HostUpdate` is disabled by default. Enable it only after an external APT/systemd updater is installed; it writes a request file and never runs package-manager commands itself.
22. The Codex submenu will query live model names and effort choices when the configured executable is reachable.

## First Launch Checklist

When you launch the app for the first time, work through this list in order.

1. Choose a private, writable data folder outside all workspaces.
2. Make sure the Telegram bot token is configured.
3. Make sure `TelegramBot.Enabled` is `true`.
4. Start with an empty `AllowedUserIds` list only long enough to complete the setup-code capture or run `/whoami`.
5. Put your own user ID into `AllowedUserIds`.
6. Add any group chat IDs you want the bot to trust.
7. Set a workspace root that includes the repositories you want to work on.
8. Set a default working directory for Codex.
9. Configure OpenAI only if you plan to use voice notes.
10. Start the bot and send `/runtime` in private chat.

If the menu shows warnings, do not ignore them casually. They usually mean one of the required pieces is still missing.
If you leave workspace roots or the default working directory unset, the runtime falls back to the process current directory. That fallback exists for development convenience only; public, shared, or recorded setups should use explicit roots and an explicit default working directory.

For repository mode, an unset or invalid `RepositoryRoot` is a configuration failure, not a reason to fall back to an unrelated current directory.

## Run It

### Run From Source

```powershell
dotnet run --project src\Incursa.Codex.Telegram
```

That normally opens the bootstrap menu.

Use this if you want to edit config interactively before starting the bot.

### Run Directly

```powershell
dotnet run --project src\Incursa.Codex.Telegram -- --run
```

That skips the menu and starts the bot directly.

### Force The Menu

```powershell
dotnet run --project src\Incursa.Codex.Telegram -- --menu
```

### Show Help

```powershell
dotnet run --project src\Incursa.Codex.Telegram -- --help
```

### Published Binary

If you are using a published build, the binary is named `codex-telegram` on Unix-like systems and `codex-telegram.exe` on Windows.

Example:

```powershell
.\artifacts\publish\win-x64\codex-telegram.exe --run
```

The release workflow prepares these assets for signing and publication:

1. Windows x64.
2. Linux x64.
3. macOS arm64.

### Two-instance example

For two concurrent bots, create two BotFather bot accounts and keep their local configuration and state separate:

```text
C:\tools\codex-telegram-general\codex-telegram.exe
C:\tools\codex-telegram-repo\codex-telegram.exe
```

The general-purpose instance can use `CodexTelegram:Mode=GeneralPurpose` with workspace roots such as `C:\src`. The repository instance can use `CodexTelegram:Mode=Repository`, `CodexTelegram:RepositoryRoot=C:\src\docs-repo`, and a different `CodexTelegram:Workspace:DataRoot`. Set distinct `InstanceId` values when using the default state-root convention. Never use the same Telegram token or `DataRoot` for both processes.

The effective configuration order is `appsettings.json`, executable-local `appsettings.Local.json` (launch-directory fallback), user secrets, `CODEX_TELEGRAM_` environment variables, and command-line arguments. Direct `TELEGRAM_BOT_TOKEN`, `TELEGRAM_ALLOWED_USER_IDS`, `TELEGRAM_ALLOWED_CHAT_IDS`, `OPENAI_API_KEY`, and `CODEX_PATH` values are consulted only when their corresponding setting is empty.

## Set Up Workspaces And Codex Defaults

Workspaces are the directories the bot considers safe and intentional for project selection.

Do this before you start using the bot seriously:

1. Add the parent directories where your real work lives to `CodexTelegram:Workspace:WorkspaceRoots`.
2. Set `CodexTelegram:Context:WorkingDirectory` to the directory you want Codex to start in by default.
3. Set `TelegramBot:DefaultWorkingDirectory` if you want brand-new sessions to fall back to a specific directory when no project is selected yet.
4. To use an external executable outside `PATH`, set `Codex:CodexPathOverride`, `TelegramBot:CodexExecutablePath`, or `CODEX_PATH`. The startup menu uses that effective executable path for live Codex model discovery.

Useful related settings:

1. `CodexTelegram:Context:Sandbox` defaults to `workspace-write`.
2. `CodexTelegram:Context:ApprovalMode` defaults to `on-request`.
3. `CodexTelegram:Context:Model` lets you pin a default model.
4. `CodexTelegram:Context:ReasoningEffort` lets you pin a default reasoning effort for normal turns.
5. `Codex:PlanMode:ReasoningEffort` lets you pin a separate default reasoning effort for plan turns.
6. `CodexTelegram:Context:NetworkAccessEnabled` can override the Codex default network posture.
7. `CodexTelegram:Context:WebSearchEnabled` and `CodexTelegram:Context:WebSearchMode` can be used if your Codex workflow expects web search.
8. `CodexTelegram:Context:AdditionalDirectories` can grant Codex extra read access when needed.
9. `CodexTelegram:Workspace:DataRoot` moves the local state files somewhere other than the default user application data folder.

The bootstrap menu offers direct pickers for the common values in items 3 through 5, which avoids typing model IDs or effort names from memory.

## Install and sign in from private chat

1. Run the local wizard. At the bot token prompt, paste the BotFather token locally or type `!env` to use `TELEGRAM_BOT_TOKEN` without saving it. Keep that environment variable available on subsequent launches if you choose this option. Send the displayed setup code only to the bot in private and confirm the captured user locally. Skip optional voice and profile setup if you don’t need them.
2. Start polling even if model discovery is unavailable. The single allowed user controls CLI setup. With several allowed users, set `TelegramBot:RuntimeOperatorUserId` to one of their numeric IDs and restart. Groups and topics cannot administer the CLI.
3. Send `/runtime`. If the executable is missing, send `/runtime install confirm`. The bot downloads and verifies the stable native package, then checks its version and app-server. You don’t need Node or a system-wide CLI installation.
4. When prompted, send `/runtime login confirm` while at the host. Finish in the browser there within five minutes. Keep passwords, codes, callback URLs and keys out of Telegram. The CLI handles authentication under the bot’s OS account. On a headless host, send `/runtime device` for directions. Enable [device code login](https://developers.openai.com/codex/auth/#login-on-headless-devices) in account security settings or ask the workspace admin to enable it. Let active work finish. From a private interactive terminal on the host, run `Incursa.Codex.Telegram --device-login` as the service user with the same environment and settings. Include `--config <settings-file>` if the bot uses a custom file. The bot opens the selected CLI’s device flow without starting a second poller. Follow the terminal instructions in your own browser. Avoid shared terminals, transcript recording and redirection. The voice transcription key is unrelated.
5. If the reply says “Next start”, let work finish and restart the **bot** with the same settings and data directory. Send `/runtime status` again. Credentials and a responding app-server establish local readiness. Check service access with a short prompt in a disposable project.
6. Use `/status` for the selected session or `/sessions` and `/use` to reselect one. For a new workspace, choose a project and send `/new`. Check `/queue` and `/tail` before resending anything interrupted.

## Verify The Private Chat Flow

After the bot is running, test it in a private chat before you move on to groups.
For release validation, use the fuller checklist in [manual-test-plan.md](manual-test-plan.md).
For everyday operation after this smoke test, use [usage.md](usage.md).

Suggested sequence:

1. Send `/projects`.
2. Add one known repository with `/project add <absolute path>`.
3. Confirm the selected project with `/project current`.
4. Start a session with `/new`, or use `/new <name>` when you want a specific name.
5. Send a plain text message.
6. Confirm the bot replies with active-session output.
7. Try `/doctor`, `/tail`, `/status`, `/model`, and `/thinking`.

If that flow works, the core integration is healthy.

Label this result accurately: it is a live private-chat smoke result only when performed against a real bot and a real Codex installation. Unit tests, scripted Codex doubles, and a successful build do not prove Telegram delivery or Codex authentication.

If the bot never replies, stop and check:

1. Token.
2. `TelegramBot.Enabled`.
3. Allowlist.
4. Current working directory.
5. Whether you are talking to the right bot.

## Use The Bot In A Group

If you want the bot in a group chat, add the bot to the group and send `/trust` there from an allowlisted admin account. Group and forum-topic messages require both an allowed user and a trusted chat.

Group behavior:

1. The bot should still be tested privately first.
2. Group IDs are numeric and often negative.
3. A group must be trusted in addition to the individual Telegram user.
4. Plain text in a trusted group root can auto-route to that group's active session, which makes one group per project a simple workflow.
5. If the group is busy, privacy-mode behavior and allowlists matter more than in a private chat.

Recommended group workflow:

1. Add the bot to the group.
2. If necessary, make it an admin with topic-management rights.
3. Send `/trust` in the group from the allowlisted admin account.
4. Decide whether privacy should stay enabled. With privacy enabled, Telegram may only deliver commands and mentions to the bot.
5. Use `/project add <path>` or `/projects` in the group root, then send a normal message or `/new` to start the group's default session.

## Use The Bot In Forum Topics

Forum topics are the cleanest way to run multiple Codex threads inside one supergroup.

The supported flow is:

1. Create or convert the group into a forum-enabled supergroup.
2. Make sure the bot has the rights needed to create or manage topics.
3. Use `/topic new <name>` to create a new topic and matching Codex session.
4. Optionally use `/topic new <name> | <absolute directory path>` to start the topic in a specific project.
5. Use `/topic attach [sessionId]` to bind the current topic to an existing session.
6. Use `/topic current` to see the active binding.

Behavior to remember:

1. `/topic new` only works in a forum-enabled supergroup.
2. If the bot does not have the needed rights, topic creation will fail.
3. If ordinary text appears to do nothing in a topic, use `/send <text>` or revisit privacy settings.
4. If Telegram rejects a reply to a stale, closed, or deleted topic, the bot does not retry the message in the group root.
5. The topic thread ID is useful when you want to debug or trace where messages are going.

## Voice Notes, Audio, And Attachments

The bot handles more than plain text.

1. Voice notes are transcribed before they are sent to Codex; Codex receives the resulting text, not raw Telegram audio.
2. Audio transcription requires an OpenAI API key.
3. `ffmpeg` is used only when the bot needs to transcode downloaded audio into a format OpenAI accepts directly. Telegram voice notes commonly need this because they often arrive as OGG/OPUS.
4. If `ffmpeg` is missing when conversion is needed, the bot replies with setup guidance and does not send the audio message to Codex.
5. The bot rejects audio shorter than `TelegramBot:MinAudioDurationSeconds` or longer than `TelegramBot:MaxAudioDurationSeconds` before download.
6. Images and documents are forwarded to Codex.
7. Large media files still have practical upload and API limits, so keep expectations realistic.

If voice transcription fails, check these first:

1. `OpenAI:ApiKey`.
2. `OpenAI:Model`.
3. `OpenAI:FfmpegPath` if the failing audio format needs transcoding.
4. `OpenAI:RequestTimeoutSeconds` if the transcription request needs more time than the configured limit.
5. Whether `ffmpeg` is actually available on the machine that runs the bot.

## Command Reference

The bot's built-in help text is the final authority, but this is the practical summary.
For workflow-oriented usage after setup, see [usage.md](usage.md).
For a complete parameter-by-parameter reference, see [command-reference.md](command-reference.md).

| Command | What it does | When to use it |
| --- | --- | --- |
| `/help` | Shows the supported commands and basic usage. | Start here if you forget the syntax. |
| `/whoami` | Shows your Telegram user ID, chat ID, and topic thread ID. | Use this during bootstrap and debugging. |
| `/version` | Shows the running app version. | Use when Telegram behavior does not match the docs or release notes. |
| `/projects` | Lists configured project directories. | Use before selecting or adding a project. |
| `/project add <path>` | Adds a project directory and selects it. | Use when you want to make a repo available to Codex. |
| `/project <number|name|path>` | Selects a known project. | Use when multiple projects exist. |
| `/project current` | Shows the current project binding. | Use to confirm what the conversation is anchored to. |
| `/topics` | Lists Telegram topics and chat sessions in the conversation. | Use in chats with multiple topic threads. |
| `/topic list` | Same as `/topics`. | Use whichever form is easiest to remember. |
| `/topic new <name>` | Creates a new forum topic and a new Codex session. | Use in a forum-enabled supergroup. |
| `/topic new <name> | <path>` | Creates a new topic and session in a specific project directory. | Use when you want the topic tied to a particular repo. |
| `/topic attach [sessionId]` | Binds the current forum topic to an existing Codex session. | Use when you want a topic to resume work instead of creating a new session. |
| `/topic current` | Shows the active topic/session binding. | Use to confirm where the topic is connected. |
| `/sessions` | Shows active and Telegram-managed sessions. | Use to resume or inspect current work. |
| `/sessions all [count]` | Shows recent Codex history. | Use when you need older sessions that are not active. |
| `/new [name]` | Creates and selects a new Codex session. | Omit the name to auto-generate one from the active project. |
| `/use <sessionId>` | Selects an existing session. | Use to continue a previous thread. |
| `/send <text>` | Sends text to the active session. | Use when plain text is not automatically routed. |
| `/steer <text>` | Adds steering text to the active turn. | Use when you want to guide a live session. |
| `/queue` | Shows queued prompts with Send now, Edit, and Delete buttons. | Use when you want to inspect or change prompts waiting behind an active turn. |
| `/model [model] [thinking <effort>]` | Shows or changes the selected session model. | Use when you need to switch the active model. |
| `/thinking <minimal|low|medium|high|xhigh>` | Changes the reasoning effort for the selected session. | Use when you want more or less reasoning budget. |
| `/goal [objective|clear|pause|resume|complete]` | Shows or changes the selected session goal. | Use when you want Codex to track an explicit objective for the thread. |
| `/tail [count]` | Shows recent output and keeps following the session. | Use while waiting on a live turn. |
| `/status [sessionId]` | Shows session status and compact Codex usage when available. | Use when you want a quick health check. |
| `/handoff [sessionId]` | Emits bounded task, run, command, and review context into Telegram. | Use when you want a reviewable handoff without transferring a workspace. |
| `/usage` | Shows five-hour and weekly Codex usage and reset times. | Use when planning around Codex usage blocks. |
| `/doctor` | Explains authorization, routing, active project/session, workspace roots, outbound queue state, and the next best action. | Use when setup, group routing, or output delivery feels unclear. |
| `/outbound` | Shows outbound Telegram queue status. | Use when messages seem delayed or missing. |
| `/stop [sessionId]` | Gracefully stops a session. | Use when you want to end work cleanly. |
| `/restart confirm` | Explains that restart is managed outside this standalone process. | Use when you need the correct restart procedure for your terminal, service manager, or scheduled task. |
| `/update status` / `/update confirm` | Inspects or requests a host update through the Debian updater service. | Use only on a Debian install with the updater enabled and the worker drained. |
| `/kill <sessionId> confirm` | Hard-stops a session. | Use only when graceful stop is not enough. |
| `/rename <sessionId> <new name>` | Renames a session. | Use to make a session list easier to scan later. |
| `/forget <sessionId>` | Hides a stopped or exited session without deleting logs. | Use when you want to clean up the visible list. |

Task workspace provisioning is available through the R3 task flow. Set CodexTelegram:Workspace:TaskWorktreeRoot to a writable operator-owned directory when using managed worktrees, and keep TaskDevelopmentPortRangeStart/TaskDevelopmentPortRangeEnd inside an unused local range. Use `/task new [name] [| baseRef]` after selecting a project; it creates a new Codex session in the allocated worktree and records the task against the current authorized Telegram conversation. For a coordinator, use `/task remote <workerId> [name] [| baseRef] [| recipeId]` after configuring the worker in Repository mode with the admitted repository root; this creates the worktree and session on that worker, and subsequent text/Plan/steer/stop/kill operations are forwarded through the authenticated worker boundary. Stop the session before `/task release <taskId> confirm`; `/task discard <taskId> confirm` is the separate explicit path for discarding dirty work. Remote workspace lifecycle is not relayed yet. The flow does not silently move an existing session or replay a prompt.

There are also convenience behaviors that do not require a command:

1. Plain text in a private chat usually continues the active session.
2. Plain text in a topic usually continues that topic's session.
3. If there is no active session yet, the first message can create one automatically.
4. Images, documents, and other attachments are forwarded to Codex.
5. Voice notes are transcribed first.
6. You can also use the inline control phrase `Codex settings model <model> thinking <effort>: <prompt>` if you want to steer a turn in the message text itself.

## Local State

The app keeps state on disk so it can remember projects, sessions, and conversation bindings.

The important files are:

1. `appsettings.Local.json` for local configuration.
2. `projects.json` for the project catalog.
3. `telegram-state.json` for Telegram conversation state.
4. Thread manifest files for Codex session tracking.

The data root defaults to the user's application data folder unless you override `CodexTelegram:Workspace:DataRoot`.
The active topic/session follow map is rehydrated from `telegram-state.json` on startup, but it is still derived state rather than a separate durable file.

Important guarantees:

1. Secret values are not supposed to be written into the local state files.
2. The local state is machine-local.
3. If you move the data root, move it intentionally and keep the old path around until you know the new one works.

For restart, backup, and token-rotation procedures, see [operations.md](operations.md).

## Advanced Runtime Tuning

Most new users can ignore this section.

If you are tuning a busier bot or a noisy session, the outbound queue settings matter:

1. `TelegramBot:Outbound:Enabled`
2. `TelegramBot:Outbound:GroupMinimumSendIntervalSeconds`
3. `TelegramBot:Outbound:PrivateMinimumSendIntervalSeconds`
4. `TelegramBot:Outbound:GlobalMaxMessagesPerSecond`
5. `TelegramBot:Outbound:MaxMessageChars`
6. `TelegramBot:Outbound:MaxBufferedCharsPerDestination`
7. `TelegramBot:Outbound:MaxBufferedMessagesPerDestination`
8. `TelegramBot:Outbound:FlushIntervalMilliseconds`
9. `TelegramBot:Outbound:SendTimeoutSeconds`
10. `TelegramBot:Outbound:IncludeProgressMessages`
11. `TelegramBot:Outbound:AgentMessageUpdateMinChars`
12. `TelegramBot:Outbound:AgentMessageUpdateMaxChars`
13. `TelegramBot:Outbound:BatchWindowSeconds`
14. `TelegramBot:Outbound:DropPolicy`
15. `TelegramBot:Outbound:DebugPreambleEnabled`

The app also clamps several of those values to safe ranges at startup, so wildly out-of-range values will be normalized rather than trusted blindly.
`DebugPreambleEnabled` can also be changed at runtime with `/debug on`, `/debug off`, and `/debug reset`; when enabled, every Telegram text message is prefixed with diagnostic source, chat/topic, session, turn, and active-turn metadata.

`TelegramOutput` controls how Codex turn output is projected into Telegram:

1. `TelegramOutput:PresentationMode` is `Compact` by default. Allowed values are `Compact`, `Verbose`, `LiveCard`, `Balanced`, and `FinalOnly`; `milestones` is a runtime alias for `Balanced`.
2. `TelegramOutput:TextFormat` is `PlainText` by default. Set it to `SafeMarkdownV2` only for the constrained safe formatter; malformed or unsupported markup, unsupported transports, and unsafe chunk boundaries fall back to literal plain text.
3. `TelegramOutput:HistoryRetentionDays` controls how long normalized operational history is retained in memory.
4. `TelegramOutput:MaxHistoryEventsPerTurn` caps retained operational history for one turn.
5. `TelegramOutput:CaptureProgressHistory` controls whether low-value progress text is retained instead of summarized.
6. `TelegramOutput:LiveCardMinEditIntervalSeconds` throttles non-critical live-card edits.
7. `TelegramOutput:CompactPulseIntervalSeconds` throttles compact still-working pulses.

Proposed configuration example:

```json
{
  "TelegramOutput": {
    "PresentationMode": "Balanced",
    "TextFormat": "SafeMarkdownV2"
  }
}
```

Use `/output mode` to inspect or temporarily change the runtime presentation mode. Use `/turn updates`, `/turn full`, `/turn progress`, and `/turn final` to inspect retained operational history without enabling debug capture.

For interface-level diagnostics, `TelegramDebugTrace` controls local JSONL capture:

1. `TelegramDebugTrace:Enabled`
2. `TelegramDebugTrace:TraceDirectory`
3. `TelegramDebugTrace:CaptureInputText`
4. `TelegramDebugTrace:CaptureOutputText`
5. `TelegramDebugTrace:CaptureAttachmentMetadata`
6. `TelegramDebugTrace:CaptureAttachmentCopies`
7. `TelegramDebugTrace:FullCaptureTtlMinutes`
8. `TelegramDebugTrace:MaxTraceFileBytes`
9. `TelegramDebugTrace:RetentionDays`

Leave capture off by default. Use `/debug capture on` for metadata-only capture, and `/debug capture full on [minutes]` only when you need redacted full text bodies for a short debugging window. Trace files live under `TelegramDebugTrace:TraceDirectory` when configured; otherwise they live under the data root in `telegram-traces`.

`CaptureAttachmentCopies` is a separate content-capture switch. It defaults to `false`, and files are copied only while full capture is active. When enabled, copies are written beside the trace file under `telegram-traces/yyyyMMdd/<traceId>.attachments/`.

## Troubleshooting

### The bot does not reply at all

Check these in order:

1. The bot token is correct.
2. `TelegramBot.Enabled` is `true`.
3. The bot process is actually running.
4. Your user ID is in `AllowedUserIds`.
5. The chat is trusted with `/trust`, or the chat ID is in `AllowedChatIds`, if you are in a group or forum topic.
6. You are talking to the right bot account.
7. The executable folder contains the `appsettings.Local.json` file you think it does.

### `/whoami` does not work

Check these first:

1. The bot is running.
2. The token is valid.
3. You started with an empty allowlist only long enough to discover your ID.
4. You did not accidentally talk to a different bot.

### Plain text works in private chat but not in a group or topic

This is usually one of these:

1. Privacy mode is still blocking ordinary group messages.
2. The bot is not allowed in the chat.
3. The chat ID is not on the allowlist.
4. The group is not a forum-enabled supergroup when you are trying to create topics.

Use `/send <text>` when you want to force a message into the active session.

### The bot cannot find `codex`

Send `/runtime status` to check the selected executable and `/runtime check` to compare versions. If setup fails, see [CLI recovery](operations.md#cli-maintenance). An external CLI can also be selected with an absolute executable path in `Codex:CodexPathOverride`, `TelegramBot:CodexExecutablePath` or `CODEX_PATH` when there is no managed selection.

For two instances that need separate Codex identities, use separate OS accounts or a Codex-supported per-process auth location; do not put auth state in either `appsettings.Local.json` or a repository. The Telegram bot token and Codex auth are separate credentials.

### Voice notes fail

Check these:

1. `OpenAI:ApiKey` is set.
2. `OpenAI:Model` is valid for transcription.
3. `ffmpeg` is installed.
4. `OpenAI:FfmpegPath` points at the right executable if `ffmpeg` is not on `PATH`.

### `/topic new` fails

Check these:

1. The chat is actually a forum-enabled supergroup.
2. The bot has the rights needed to create topics.
3. The topic title is not empty.
4. The target project path is valid and allowed.

### The menu keeps writing config in the wrong place

Remember that `appsettings.Local.json` is written beside the executable by default.

If you want it in a specific folder, put the binary in that app folder and run that binary.

## Security And Operations

Treat these as secrets:

1. Telegram bot token.
2. OpenAI API key.
3. Any local credential or auth state that belongs to Codex.

Operational rules that keep this repo sane:

1. Keep `appsettings.Local.json` out of version control.
2. Use allowlists instead of trusting all Telegram users.
3. Rotate the Telegram token with BotFather if you leak it.
4. Keep group membership and privacy settings intentional.
5. Start in private chat before you trust a group workflow.

## External References

These are the official Telegram pages most relevant to this app:

1. [Telegram Bot Features](https://core.telegram.org/bots/features)
2. [Telegram Bot API](https://core.telegram.org/bots/api)
3. [Telegram Bot FAQ](https://core.telegram.org/bots/faq)

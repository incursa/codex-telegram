---
title: "BotFather Setup"
---

# BotFather Setup

Use this guide when creating the Telegram bot account that Incursa Codex Telegram will run behind.

Telegram's official bot-management documentation is [Telegram Bot Features](https://core.telegram.org/bots/features). Telegram documents `/setdescription`, `/setabouttext`, `/setcommands`, `/setjoingroups`, and `/setprivacy` as BotFather management commands, and notes that privacy mode affects which group messages a bot receives.

## Recommended First-Release Posture

Use this posture unless you are intentionally demoing group or forum-topic behavior:

1. Private chats enabled.
2. Group joins disabled.
3. Privacy mode enabled.
4. Commands configured for discoverability.
5. No token, local path, or private project detail in public bot text.

This keeps the first setup path narrow: one allowed Telegram user talking to one local Codex installation.

## Automated setup

After creating a bot and configuring its token, run these commands as the bot service user with the same configuration and environment as the service. The Debian wrapper supplies the config path. For a portable installation, run the binary in its working directory and add `--config /path/to/appsettings.Local.json` if needed.

```sh
codex-telegram --preview-telegram-profile
codex-telegram --sync-telegram-profile
```

Preview works offline without a token. Sync uses the [Telegram Bot API](https://core.telegram.org/bots/api#setmycommands) and exits without starting a second poller, binding a port or sending a chat message. It replaces the default command list for the selected workspace mode. Repository bots advertise `/repo` and omit project switching. The default settings preserve the menu button, name, description, about text and photo.

To manage additional fields, merge the following example into your local settings. Use only text intended for the public bot profile.

```json
{
  "TelegramProfile": {
    "SyncOnStartup": true,
    "ManageCommands": true,
    "MenuButton": "Commands",
    "Description": "Talk to Codex from Telegram. Access is limited to approved users.",
    "ShortDescription": "A private Codex assistant."
  }
}
```

- `SyncOnStartup` is off by default. Enable it for a single pass whenever the enabled bot starts. A failed Telegram operation is reported on standard error and does not prevent polling. For command updates only, set `CODEX_TELEGRAM_TelegramProfile__SyncOnStartup=true` in the service environment.
- Set `ManageCommands` to `false` if you maintain the default command list yourself. The sync leaves chat-specific and language-specific command lists alone.
- `MenuButton` accepts `Keep` (default), `Commands`, or `MiniApp`. `MiniApp` sets **Open Codex** as the default [private chat menu button](https://core.telegram.org/bots/api#setchatmenubutton). It requires `TelegramMiniApp:Enabled` and a public HTTPS `TelegramMiniApp:PublicUrl`. Confirm the URL works from your phone first.
- `Name`, `Description` and `ShortDescription` (About) accept up to 64, 512 and 120 characters respectively. Omitted or blank values keep the current settings. The CLI accepts `ProfilePhotoPath` as an absolute path to an approved image. Startup skips photos to avoid repeated uploads.
- Preview lists managed fields without printing their contents. Sync reports each operation independently. Exit code 0 means success, 1 indicates an API failure or timeout, and 2 indicates invalid configuration. A failed operation does not undo other successful writes. Correct the setting and rerun sync.
- Turning off startup sync stops future writes. Restore previous public settings explicitly if needed. Use BotFather for creating the bot, managing its token, privacy settings and group membership policy.

The interactive wizard also supports a one-time setup under **Telegram and admins** → **Reapply command menu and optional profile setup**. After changing workspace mode, repeat setup or run sync. Use `/help all` while the picker refreshes.

## Create The Bot

Open a Telegram chat with `@BotFather` and send:

```text
/newbot
```

Suggested display name:

```text
Incursa Codex
```

Suggested username pattern:

```text
<your-name-or-org>_codex_bot
```

The username must be unique and must end in `bot`.

After BotFather returns the token, store it in the app setup menu, `appsettings.Local.json`, user secrets, or environment variables. Do not paste the token into public issues, screenshots, docs, commits, or demo videos.

## Set Description

The description appears when a user first opens the bot conversation.

Send this to BotFather:

```text
/setdescription
```

Choose your bot, then paste:

```text
Talk to a local Codex CLI session from Telegram. This bot runs on the operator's machine, uses an explicit allowlist, and only works after local setup.
```

## Set About Text

The about text is a shorter profile summary.

Send this to BotFather:

```text
/setabouttext
```

Choose your bot, then paste:

```text
Private Telegram control surface for a local Codex CLI session.
```

## Set Commands

The command list appears in Telegram's command picker when users type `/`.

Send this to BotFather:

```text
/setcommands
```

Choose your bot, then paste:

```text
help - Show supported commands
home - Show the bot home and active session
whoami - Show Telegram user, chat, and topic IDs
trust - Trust the current group or forum chat
setup - Configure private local bot settings
doctor - Diagnose authorization, routing, project, session, and queue state
projects - List known local projects
project - Select, add, or show the current project
new - Create and select a Codex session
task - Create or inspect an isolated task workspace
pair - Approve or revoke a read-only browser session
worker - Inspect or drain this Codex worker
resume - Resume a Codex session
sessions - List active and managed sessions
use - Select an existing session
send - Send text to the active session
steer - Steer the active turn
drafts - Review saved drafts in this chat
queue - View, edit, send, or delete queued prompts
status - Show session status and compact usage
stop - Stop the active or selected session
topic - Manage forum-topic sessions
handoff - Emit a bounded task and review handoff
```

For a repository-mode bot, replace `projects` and `project` with:

```text
repo - Show repository status and guidance
```

Advanced commands such as `/model`, `/thinking`, `/goal`, `/tail`, `/usage`,
`/debug`, `/outbound`, `/output`, `/topics`, and `/restart` remain supported as slash
commands even when they are omitted from the compact picker.

`/output mode balanced` is the middle-ground presentation choice for concise
milestones and sparse still-working pulses. It can be used directly even when
the picker is stale; `TelegramOutput:TextFormat=SafeMarkdownV2` is an optional
local setting for constrained formatting and does not change BotFather profile
ownership.

Command behavior:

1. Keep the command descriptions short; Telegram rejects invalid command definitions.
2. BotFather may take a few minutes to reflect command-list changes in every client.
3. Telegram's command picker lists top-level commands only, so `/queue edit`, `/queue delete`, and `/queue send` stay under the `/queue` entry.
4. `/kill`, `/rename`, and `/forget` are supported but intentionally omitted from the public command picker to keep the common menu simple. They remain documented in [command-reference.md](command-reference.md).

## Group Join Setting

For private-chat-only use, disable group joins:

```text
/setjoingroups
```

Choose your bot, then choose the option that prevents adding it to groups.

If you want group or forum-topic support, enable group joins and read [menus.md](menus.md) and [command-reference.md](command-reference.md) before relying on it.

The group setting only controls whether the bot may be added. It does not authorize messages. Runtime authorization still requires an allowlisted user and, for groups/forums, a trusted or config-allowlisted chat. Forum topics additionally require a forum-enabled supergroup and the relevant bot permissions.

## Privacy Mode

For private-chat-only use, privacy mode can stay enabled:

```text
/setprivacy
```

Choose your bot, then keep privacy enabled.

If you want ordinary group text to route to Codex, privacy mode may need to be disabled. That is an advanced mode. With privacy enabled, Telegram generally limits group updates to commands, mentions, replies, inline messages, and service messages.

When privacy mode is enabled, test the intended group workflow with a command, mention, or reply before concluding that the bot is offline. `/send <text>` is the explicit manual dispatch fallback.

## Optional Profile Media

The guided setup can optionally apply an operator-approved profile photo through `setMyProfilePhoto`. Published builds include the project-owned `Assets/codex-telegram-logo.png`; the wizard offers it when present. You can instead provide a custom image or skip the step. If the installed Telegram client cannot apply the photo, use `/setuserpic` below and upload that file manually.

Use a neutral avatar if you are recording or sharing setup:

```text
/setuserpic
```

Avoid screenshots or profile images that contain local paths, tokens, private repositories, customer names, or private transcripts.

## Token Rotation

If the token is exposed, rotate it immediately:

```text
/revoke
```

After rotation:

1. Update the token in Incursa Codex Telegram configuration.
2. Restart the bot process.
3. Send `/doctor` in the private chat.
4. Confirm the old token is no longer present in any tracked file, screenshot, transcript, or release note.

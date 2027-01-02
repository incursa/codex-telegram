---
title: "BotFather Setup"
---

# BotFather setup

Create the bot once in [@BotFather](https://t.me/BotFather). The local wizard can take care of the rest of the private setup, including the command picker, Menu button, public profile and group privacy.

## Create and pair the bot

1. Send `/newbot` to `@BotFather`. Pick a display name and a unique username ending in `bot`.
2. Run the wizard on the bot host. Paste the token into the local token prompt or use `!env` to read `TELEGRAM_BOT_TOKEN` without saving it. Anyone with the token can control the bot. Keep it out of chats, screenshots and logs.
3. Open the bot link shown in the terminal. Send the one-time pairing code in a private message and confirm the captured user locally.
4. Check the target username, group settings and public text before choosing an option. Press Enter to leave Telegram settings unchanged.

| Wizard choice | What changes on Telegram |
| --- | --- |
| 1. Private setup | Replace default commands, enable the commands button, disable group joins and enable group privacy. Keep the name. Fill only missing description, About text and photo using the displayed copy and bundled logo. |
| 2. Commands and Menu only | Replace default commands and enable the commands button. Keep the profile and group settings. |
| 3. Customize | Update commands and the Menu button plus the public fields you select. Leave a field blank to keep it. Review the changes before confirming. Group settings stay as they are. |

**Already using groups?** Choose 2 or 3. Private setup can stop ordinary group messages from reaching the bot. It doesn't remove existing groups or change the local allowlists. Existing Mini App buttons, language-specific commands and per-chat overrides stay in place with every choice.

## Retry or update the menu

In the terminal, open **Telegram and admins** and choose **Telegram setup**. Each setting has its own result. The wizard checks current settings before applying changes and keeps working if a step fails. A retry of private setup skips fields that already match or have custom profile content. A custom photo selection explicitly replaces the current photo.

From the operator's private chat, open `/home`, choose **Settings**, **Update bot menu**, then **Apply menu**. This updates only the default picker and Menu button for the bot. Use it when changing workspace mode or updating the list of shortcuts. It leaves the bot version, CLI, public profile and group settings alone. There's no background sync.

If the picker takes a while to refresh, type `/home` or `/help`. If Telegram rejects a change, check the reported setting and try again or use the manual commands below.

## Manual profile settings

For a custom display name use `/setname` in `@BotFather`. Use `/setdescription` for the introduction shown when someone opens the chat. For example, “Use /home to start a task, check progress or find help.”

Use `/setabouttext` for the shorter text shown on the profile and shared with a link to your bot. For example, “Private access to a local Codex session.” Keep workspace names, local paths and customer information out of public fields.

## Set Commands

Type `/` in your bot chat to see eight shortcuts. Each works without extra text. Start with `/home` for the main menu or `/status` for the current session. Use `/help` to find other commands.

If setup skipped the command list or Telegram rejected it, send `/setcommands` to `@BotFather`, select your bot and paste the list for your workspace mode.

### General purpose

```text
home - Open the main menu
status - Check session progress
sessions - Switch sessions
new - Start a new session
projects - Choose a project
queue - Review queued prompts
usage - Check limits and resets
help - Find more commands
```

### Repository

```text
home - Open the main menu
status - Check session progress
sessions - Switch sessions
new - Start a new session
repo - Check repository status
queue - Review queued prompts
usage - Check limits and resets
help - Find more commands
```

The picker is shared across private and group chats. Use `/panel` in private for session controls. The designated operator can use `/runtime` in private to set up the CLI, sign in or check for upgrades. If the picker hasn't refreshed, you can still type commands from the [command reference](command-reference.md).

## Group joins and privacy

Private setup uses [setMySettings](https://core.telegram.org/bots/api#setmysettings) to turn group joins off and privacy on. If that method is unavailable, select the bot in `@BotFather` and use `/setjoingroups` to disable group joins and `/setprivacy` to enable privacy.

For groups or forums, allow group joins in `@BotFather` and read [menus.md](menus.md) and [command-reference.md](command-reference.md). The bot still requires an allowlisted user and a trusted or allowlisted chat. Forum topics also require a forum-enabled supergroup and the relevant bot permissions.

Test a command, mention or reply before changing privacy. With privacy enabled, ordinary group text may never reach the bot. Use `/send <text>` for an explicit request. See [Telegram's privacy guidance](https://core.telegram.org/bots/features#privacy-mode) before disabling privacy.

## Profile photo

Private setup uses an embedded JPEG copy of the project logo if the bot has no photo. Customize lets you choose that logo or a local JPEG file. Telegram's [static profile photo API](https://core.telegram.org/bots/api#inputprofilephotostatic) requires JPEG. If upload fails, use `/setuserpic` in `@BotFather`. Choose an image that contains no private information.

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

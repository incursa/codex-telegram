---
title: "Menus And Buttons"
---

# Menus And Buttons

This guide explains the Telegram buttons and interactive menus shown by Incursa Codex Telegram.

Use [README.md](../README.md) for first setup and [command-reference.md](command-reference.md) for command syntax.

## Workspace Mode In The Admin Menu

The terminal menu's workspace section is the configuration surface for the host mode:

1. `GeneralPurpose` keeps the existing workspace-root/project browser behavior.
2. `Repository` requires one `RepositoryRoot` and is intended for a dedicated bot instance.
3. `RepositoryDisplayLabel` is optional operator-facing text; it is not a filesystem path.
4. `InstanceId` is an optional state-partition label. Use a distinct explicit `DataRoot` when running more than one instance.

These settings affect workspace scope. They do not change `Compact`, `Verbose`, `LiveCard`, `Balanced`, or `FinalOnly` Telegram output presentation.

## Bootstrap/Admin Menu

The terminal menu appears when the app starts without `--run` in an interactive terminal.

Use it to configure:

1. Telegram token and admin allowlist.
2. Optional trusted-chat setup for groups/forums.
3. OpenAI transcription key and model.
4. Codex executable path.
5. Codex default model, thinking effort, and plan-mode thinking effort.
6. Workspace roots and default working directory.
7. Local state root.

Behavior:

1. The menu writes `appsettings.Local.json` beside the executable by default.
2. Stored secret values are not displayed back in plain text.
3. `!clear` clears fields when the prompt says clearing is supported.
4. When Codex is reachable, the menu can use live Codex model and effort choices.
5. If Codex is not reachable, the menu falls back to curated examples.

The menu's live model and effort pickers are convenience aids. If discovery is unavailable, choose a curated value or enter a known value manually, then verify the resulting session with `/status`. A picker value is not proof that the selected model is available to the authenticated Codex account.

Use **Telegram and admins** and choose **Telegram setup** to update the command picker, apply private settings or customize the public profile. Press Enter to skip. For group bots, choose the menu-only option. See [BotFather setup](botfather.md) for the exact changes.

## Home

Send `/home`, `/menu` or `/start`. With a selected session, Home shows the session name, where new work starts, and any waiting or uncertain sends. For example, a general-purpose bot shows these choices.

```text
Home · Checkout fixes
New sessions · storefront
Send a message to continue.

[ Session     ] [ Queue    ]
[ New session ] [ Sessions ]
[ Projects    ] [ Usage    ]
[ Settings    ] [ Help     ]
```

A repository bot shows **Repository** instead of **Projects**. With no session selected, the private operator also gets **CLI setup** and **Bot menu**. A message can start a session automatically once the runtime and workspace are ready. With an empty project list, the private operator can also tap **New session** to use the valid default folder shown on Home.

- **Help** groups actions by task. **Commands** or `/help all` opens the longer reference.
- **Settings** links to reply style, usage and private text input preferences. Model and thinking choices appear for a selected session.
- In private chat the operator also gets CLI setup, machines and **Update bot menu**. Check the preview before choosing **Apply menu**. This updates Telegram's default slash commands and Menu button for everyone. It preserves Mini App buttons. It doesn't install a new bot or CLI version. See [Telegram setup](botfather.md).
- Most menus update in place. **Home** and **Session** return to the main controls. The live card keeps updating while its buttons open separate messages. On a long reply only the last part has buttons.

## Choose a project or session

**Projects** chooses where new sessions start. **Sessions** chooses an existing conversation and follows its output. The current selection has a check mark. Choose a name directly. **Previous** and **Next** move through five choices at a time. The picker hides local paths.

Use **History** in the session list to browse older work, or `/sessions all 20`. **Show more** expands a shorter list. Choose **New session** to start fresh in the current project. For a new local project use `/project add <absolute path>` in a private chat.

## Session controls

Open **Session**, `/status` or, in private chat, `/panel`. The first lines show the state, elapsed time or last activity, and any problem that needs attention. The remaining lines show the model, thinking effort, reply style, queue count and available usage.

- **Add input** opens a draft. **History** shows recent replies. **Queue** lists pending work.
- During work, use **Steer** for a correction or **Queue next** for later. In private chat, **Interrupt and pause queue** asks the local runtime to stop the current turn and holds queued messages. Check History before resuming.
- **Answer question** appears for a pending plan question. Use **More** then **Approvals** to review it and recent decisions in private chat.
- **More** also opens updates, usage, reply style, diagnostics and session settings. **Stop session** asks before clearing that session's queue.
- **Refresh** checks the same session. **Home** shows the current selection for the chat.

## Model and thinking

Open **Model** or **Thinking** from Settings or the session's **More** menu. A check mark identifies the current choice. Selecting a button updates that session. Up to eight models are shown. For other available models, use `/model <model> thinking <effort>`. Use `/thinking <effort>` to change only the reasoning effort.

## Reply style

The operator can use **Settings** then **Reply style** or `/output mode` in private chat. Changes affect every chat on the running bot. Choose **Use default** to clear the override. Restarting also restores the configured style. If you switch away from **Live card** while a request runs, the bot stops progress updates and tries to mark the existing card as finished when the request ends.

| Choice | Behavior |
| --- | --- |
| `Compact` | Durable final output plus sparse still-working pulses. |
| `Verbose` | Durable progress and update messages according to the normal filters. |
| `LiveCard` | Progress is projected into one editable card; final output remains durable. |
| `Balanced` | Concise lifecycle/tool milestones plus sparse pulses for routine work; final output, errors, approvals, and artifacts remain durable. |
| **Final only** (`FinalOnly`) | Typing, then the answer. Questions, errors and files still arrive. |
| **Use default** | Clears the runtime override and returns to configured `TelegramOutput:PresentationMode`. |

`milestones` and `milestone` are slash-command aliases for `Balanced`. The presentation picker does not change `TelegramOutput:TextFormat`: `PlainText` is the default, while `SafeMarkdownV2` is an opt-in constrained formatter. Unsupported transports and unsafe chunk boundaries fall back to plain text. Use the slash command when a stale picker is unavailable.

## Live turn card

Use `/output mode live` to follow work in one editable message. The first line shows the state and elapsed time. A short activity and a preview of the latest reply appear when available. The timer keeps updating during quiet periods.

```text
Working · 1m 24s
Running a command

I found the failing test. I’m checking the fix now.
```

- **Updates** opens recent activity. You can also use `/turn updates`.
- **Controls** opens the session panel. Use `/panel` to open it directly.

Replies and errors arrive separately. When the card says **Done**, **Stopped** or **Failed**, a queued message can still be on its way. Internal retries keep the same card. A new request after completion gets a fresh card near its prompt.

In private chat, send `/live` or open **Session** and tap **Live here** to bring the current card to the bottom. This works even if you hid the old message. It doesn't repeat the request or switch the reply style.

Telegram doesn't tell the bot where you've scrolled. For a running local turn in the selected private session, the bot checks every five seconds for two newer bot messages or one longer than 320 characters. It skips other live cards and repeated edits. After the first ten seconds it can post a replacement without sound, at most once a minute. It waits while a question needs an answer or messages are waiting for delivery. When possible it changes the previous card to “Progress continues below.” and removes its buttons. It doesn't pin or delete messages. Set `TelegramOutput:KeepLiveCardRecent` to `false` to keep only manual moves.

## Quiet replies

For a conversation with typing and the answer, the operator can set two preferences in private chat.

1. Under **Settings** → **Reply style**, choose **Final only**. This applies to all chats on the running bot.
2. Under **Settings** → **Text input**, choose **Send directly**. Short messages in this conversation start work immediately when idle. Busy sessions, voice notes, files and long pastes still use drafts. An existing draft keeps accepting input. Choose **Draft first** to review every prompt before the send timer runs out.

Each preference has its own **Use default** button. Both overrides clear on restart. To skip the draft for just one request, send `/send check the tests`.

While local work runs, look for Telegram's typing indicator. Open **Session** any time to check progress. You can still answer questions, receive files and see failures.

Reply style doesn't change the model or its reasoning effort. Choose **Compact** for occasional reminders or **Balanced** for short milestones.

## Tail Output

Open recent output:

```text
/tail
```

Behavior:

1. Shows recent output from the selected session.
2. Starts following the session in the current Telegram conversation.
3. Splits long output into multiple Telegram messages when needed.
4. Adds buttons to the final chunk only.

Callout:

> Use `/tail` when Telegram scrollback is incomplete. It is the operator-facing way to inspect recent Codex output without relying on every live update being visible in chat history.

## Topic Buttons

Topic commands are for forum-enabled supergroups.

Common commands:

```text
/topic new docs polish
/topic current
/topic attach <sessionId>
/topics
```

Button behavior:

1. `/topics` lists chat roots and forum topics known to the bot.
2. Topic list entries can include session status, project name, and queued prompt count.
3. Session buttons in topic views bind or select the relevant session for that topic.

Use private chat first. Forum topics add Telegram group allowlist, privacy-mode, and permission complexity.

## Outbound Queue View

Open queue status:

```text
/outbound
```

Expected content:

1. Pending destinations.
2. Pending messages.
3. Pending chunks.
4. Pending characters.
5. Oldest waiting destination when present.
6. Global or chat-specific backoff when Telegram rate limits are active.

## Queued Prompt View

Open queued prompt controls:

```text
/queue
```

Expected content:

1. Queued prompts submitted by you for the current conversation.
2. FIFO order, short queue IDs, session names, age, prompt preview, and attachment count.
3. `Send now`, `Edit`, and `Delete` buttons per queued item.
4. Edit instructions that point to `/queue edit <id> <new text>`.
5. `/queue all` when you need to inspect your queued prompts across conversations.

Use this when output seems delayed or missing.

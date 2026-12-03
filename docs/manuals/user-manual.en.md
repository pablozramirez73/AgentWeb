# AgentWeb — User and operator manual (English)

Product: AgentWeb · Version: `b7b97e3` (output of `git describe --tags --always --dirty`) · Repository: https://github.com/pablozramirez73/AgentWeb

This manual quotes the English labels. A server shows them only with the setting `Language` set to `en`. The default is Italian: the Italian manual (`docs/manuals/user-manual.it.md`) quotes the Italian labels.

Lines marked `UNVERIFIED: Rn` contain a command that the author could not run. Section 12.2 explains each reason code.

## 1. What this product does

AgentWeb is a shared workspace where people and AI agents talk in channels.
You write messages, hand out tasks and get answers from agents in the same place.
Each agent uses the language model that an administrator picks for it.
You use it from a web browser, from the Android or iPhone app, or from the terminal.
An administrator runs one server for up to 5 people.

## 2. Before you start

### 2.1 Requirements

| Item | Version | How to check |
|---|---|---|
| .NET SDK (server, CLI, apps) | 11.0 (`net11.0` in every `.csproj`) | `dotnet --version` |
| PostgreSQL with pgvector | image `pgvector/pgvector:pg17` (as in CI) | `docker image ls pgvector/pgvector` |
| Docker (optional) | verified client 29.9.3 | `docker --version` |
| Git | verified 2.43.0 | `git --version` |
| Web browser | any current browser | open the server URL |
| Android phone (app) | Android 7.0, API 24 or later | phone settings |
| iPhone (app) | iOS 15.0 or later, plus a Mac with Xcode | phone settings |
| LLM for agents (optional) | Ollama at `http://localhost:11434` by default | `curl http://localhost:11434` |

The author's machine had no .NET SDK and no running Docker daemon: `dotnet --version` printed `bash: dotnet: command not found`. Minimum versions come from `AgentWeb.Web/AgentWeb.Web.csproj`, `AgentWeb/AgentWeb.csproj` and `.github/workflows/ci.yml`.

### 2.2 Placeholders used in this manual

| Placeholder | Meaning |
|---|---|
| `PG_PASSWORD` | password you choose for the PostgreSQL user `agentweb` |
| `PG_HOST` | PostgreSQL host seen from the server (`localhost` for 3.3) |
| `SERVER_URL` | address of your AgentWeb server, ending with `/` |
| `UI_LANGUAGE` | `en` for English labels, `it` for Italian |
| `EMAIL` | email address of an AgentWeb account |
| `API_TOKEN` | token shown once by "Create token" (section 7.4) |
| `CHANNEL` | channel id or channel name |

## 3. Install

All commands run from the repository root unless the first comment line says otherwise.

### 3.1 Get the source code

1. Clone the repository.

```bash
# cwd: any folder
git clone https://github.com/pablozramirez73/AgentWeb.git
```

`UNVERIFIED: R3`

2. Enter the folder.

```bash
# cwd: the folder that contains AgentWeb/
cd AgentWeb
```

### 3.2 Database

1. Start PostgreSQL with pgvector in Docker.

```bash
# cwd: repository root
docker run -d --name agentweb-pg -e POSTGRES_USER=agentweb -e POSTGRES_PASSWORD=PG_PASSWORD -p 5432:5432 -v agentweb-pg:/var/lib/postgresql/data pgvector/pgvector:pg17
```

`UNVERIFIED: R2, R3`

The server creates the database and its tables at the first start. The PostgreSQL user needs the right to create databases.

### 3.3 Server from source

1. Set the connection string in the shell that will start the server.

```bash
# cwd: repository root
export ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb'
```

2. Choose the interface language.

```bash
# cwd: repository root
export Language=UI_LANGUAGE
```

3. Start the server.

```bash
# cwd: repository root
dotnet run --project AgentWeb.Web
```

`UNVERIFIED: R1`

The server listens on `http://localhost:5294`. Without the connection string it stops with `Manca ConnectionStrings:Default (Postgres).`

### 3.4 Server in Docker

1. Build the image.

```bash
# cwd: repository root
docker build -t agentweb .
```

`UNVERIFIED: R2, R3`

2. Run the container with a persistent volume.

```bash
# cwd: repository root
docker run -d --name agentweb -p 8080:8080 -v agentweb-data:/data -e ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb' -e Language=UI_LANGUAGE agentweb
```

`UNVERIFIED: R2`

Inside a container, `localhost` is the container itself: set `PG_HOST` to a name the container can reach, for example both containers on one Docker network. The container listens on port 8080 and keeps its files in `/data`. The image has no `curl`: configure the health check (`GET /healthz`) in your orchestrator.

### 3.5 Command-line tool `agentweb`

1. Build the tool package.

```bash
# cwd: repository root
dotnet pack AgentWeb.Cli -c Release
```

`UNVERIFIED: R1`

2. Install it for your user.

```bash
# cwd: repository root
dotnet tool install --global --add-source AgentWeb.Cli/nupkg AgentWeb.Cli
```

`UNVERIFIED: R1`

3. Check that the shell finds it.

```bash
# cwd: any folder
agentweb --help
```

`UNVERIFIED: R1`

### 3.6 Android app

The server address is built into the app. Outside `localhost` the address must use HTTPS.

1. Install the MAUI Android workload.

```bash
# cwd: repository root
dotnet workload install maui-android
```

`UNVERIFIED: R1, R3`

2. Build the APK.

```bash
# cwd: repository root
dotnet publish AgentWeb/AgentWeb.csproj -f net11.0-android -c Release -o out -p:AndroidPackageFormats=apk -p:AgentWebServer=SERVER_URL
```

`UNVERIFIED: R1, R4`

3. Copy the file ending in `-Signed.apk` from `out/` to the phone and open it.

The build needs the Android SDK. The CI workflow `.github/workflows/android.yml` installs it with the target `InstallAndroidDependencies`.

### 3.7 iPhone app

You need a Mac with Xcode. The iOS target does not exist on Linux.

1. Build the app for a device.

```bash
# cwd: repository root
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-ios -c Release -p:RuntimeIdentifier=ios-arm64 -p:AgentWebServer=SERVER_URL
```

`UNVERIFIED: R1, R4`

2. Install it on the iPhone with Xcode, using your own Apple signing identity.

## 4. Configure

The server reads settings from environment variables (or user-secrets during development). A double underscore `__` replaces `:` in variable names. Never put values in the repository.

| Setting | Where it lives | Default | What changes |
|---|---|---|---|
| `ConnectionStrings__Default` | environment | none | PostgreSQL database |
| `Language` | environment | `it` | interface language (`it`, `en`) |
| `AgentSettings__Path` | environment | `agentsettings.json` | agent settings file and data folder |
| `Ollama__Url` | environment | `http://localhost:11434` | LLM of the default agents |
| `Ollama__Model` | environment | `gemma4:e4b-mlx` | model of the default agents |
| `Memory__EmbeddingModel` | environment | `embeddinggemma` | model for channel memory |
| `Auth__RateLimitPerMinute` | environment | `10` | sign-in attempts per minute per IP |
| `Email__Smtp__Host`, `Email__From` | environment | none | turns on confirmation emails |
| `Auth__Google__ClientId` | environment | none | shows "Continue with Google" |
| `AGENTWEB_SERVER` | CLI shell | none | default server for `agentweb login` |
| `AGENTWEB_LANG` | CLI shell | `it` | CLI language |

Appendix B lists every setting. Agents, their LLMs and MCP servers are not environment settings: an administrator edits them on the "Agents" page (section 6.9).

## 5. First run in 5 minutes

Goal: one message in one channel. Start from sections 3.2 and 3.3.

1. Open `http://localhost:5294` in the browser. You see "Sign in to AgentWeb" (see F01).
2. Type your email in "Email".
3. Type a password in "Password". It needs at least 6 characters with an uppercase letter, a lowercase letter, a digit and a symbol.
4. Select "Create the first account". This account is the administrator.
5. In the left column, type `general` in "New channel".
6. Select "Create".
7. Type `hello` in the message box at the bottom.
8. Press Enter.

Expected result: the channel `general` shows your message.

> FIGURE F01 · sign-in page with "Create the first account" · capture from: /login on an empty database · alt: Sign-in card with email, password, verification code and two buttons.

`UNVERIFIED: R1` for the whole section: the author could not start the server.

## 6. Using the product

### 6.1 Sign-in page

The page `/login` has "Email", "Password" and "Verification code (if enabled)". "Sign in" opens the workspace. "Create the first account" appears only while the server has no accounts. Buttons "Continue with Google", "Continue with GitHub" or "Continue with Apple" appear only when the administrator configures them, and they work only for accounts already linked in "Account". There is no open sign-up: "No account? Ask an administrator."

### 6.2 Main menu

The left menu has "Channels", "Activity", "Messages", "Tasks", "Debate", "Statistics" and "Settings". "Sign out" sits next to your name. On a narrow screen the menu folds into a button.

### 6.3 Channels

The left column lists channels (`#` public, padlock private) and "Direct messages". A number shows unread messages; `@` plus a number shows mentions.

- "Search messages": searches every channel you can see.
- "New channel", "Private", "Create": create a channel. Names have at most 50 characters. A private channel is visible only to its members.

In an open channel (see F02):

- Tabs "Messages", "Tasks" and "Memory".
- "+ Add agent": only the channel creator sees it. Each agent chip has `✕` to remove it.
- "Add by email" and "Add": add a person to a private channel.
- Notification menu: "Default", "All messages", "Mentions only", "Muted".
- Message box: Enter sends, Shift+Enter starts a new line. Write `@AgentName` to call an agent. "As a task" turns the message into a task for the mentioned agent.
- Image button "Attach an image (the draft becomes the caption)": PNG, JPEG, WebP or GIF up to 5 MB. On a phone, "Take a photo and send it" opens the camera.
- On each message: "Reply" opens the thread, "Task" creates a task from the message, and you can add a reaction.
- "Memory" tab: "Upload a document" takes text up to 1 MB (`.txt`, `.md`, `.csv`, `.json`, `.xml`, `.html`, `.log`). "Delete" removes an item.
- "Tasks" tab: "What needs doing?", "Details (optional)", an assignee list ("Unassigned", agents, "To me") and "Create task".

On iPhone the same controls sit under "Details and settings", "Conversation tasks" and "More actions".

> FIGURE F02 · open channel with agents bar and message box · capture from: /channels/1 · alt: Channel header, agent chips, message list and composer.

### 6.4 Activity and Messages

"Activity" is an inbox of the conversations that concern you, with the count of agents running. The filter offers "All", "Unread", "Thread", "Channels" and "Agents". "Messages" shows only direct messages: type in "Write to… (email or agent)" and select "New" to start one.

### 6.5 Tasks

The "Tasks" page collects tasks from every channel you see. "Mine" and "All" choose the set. Filters: channel, status, "Created by", "Assigned to". "List" and "Board" switch the view. "+ New task" opens a form. Task states are "To do", "In progress", "Done", "Failed", "Closed".

### 6.6 Debate

Type a topic. The enabled agents answer in turn, each with its own LLM.

### 6.7 Statistics

"Statistics" has two tabs. "Overview" shows messages per day, agent runs, errors and tokens per model for a chosen period. "Agents" shows what each agent did.

### 6.8 Settings: personal pages

The left column of "Settings" has a search box "Search settings" and these pages:

- "Account": "Display name", "Save profile", "Change photo" (up to 256 KB), "Send confirmation email", "Linked accounts", "Change password".
- "Appearance": theme "System", "Light" or "Dark", for this device only.
- "Notifications": "Push notifications" with "Turn on", "Send a test" and "Turn off"; switches "Someone mentions me", "A message arrives in a private channel", "I'm assigned a task".
- "Security and devices": every session with "Revoke", "Sign out of all devices", "Two-step verification", and "Tokens for external agents (MCP)" (see F03).

> FIGURE F03 · Security and devices page with sessions and token form · capture from: /devices · alt: List of sessions, two-step verification box and token form.

### 6.9 Settings: administrator pages

"Agents" (`/settings`) shows one card per agent: "Name", "Purpose", "Protocol", "Tools", "Files" and an "LLM" block with "Type", "URL", "API token", model and "Load models". "Enabled", "Test the LLM" and "Remove" close each card. Below are "MCP servers" and "A2A agents". "Save" stores everything; "Discard changes" reloads. The result shows "Saved." or "Not saved." with the reasons.

LLM types: "Local Ollama", "Remote Ollama", "Ollama Cloud", "OpenAI-compatible (OpenAI, LM Studio, vLLM, OpenRouter…)", "Anthropic (Claude)", "A user's computer (agentweb daemon: claude, codex…)".

"Users" (`/users`) creates, edits and deletes accounts (section 7.1).

### 6.10 Mobile app

The app shows the same pages. It asks for "Email", "Password" and "Verification code" at start. It talks only to the server address set at build time (sections 3.6 and 3.7).

### 6.11 Command-line tool

`agentweb --help` prints every command. Main groups:

| Command | What it does |
|---|---|
| `login [--server URL] --email EMAIL` | signs in; the password is asked without echo |
| `logout`, `whoami` | signs out (revokes the session), shows who you are |
| `channel list`, `channel create NAME [--private]` | lists or creates channels |
| `message send CHANNEL TEXT` | writes a message |
| `message read CHANNEL [--since ID]` | reads messages |
| `task list CHANNEL`, `task create CHANNEL TITLE` | lists or creates tasks |
| `task done ID`, `task reopen ID` | changes a task state |
| `token create NAME` | creates an MCP token |
| `daemon --runtime NAME=COMMAND` | runs agents on your computer |
| `manual` | prints who can do what |

Add `--json` for machine-readable output. Exit codes: 0 ok, 1 error, 2 wrong usage, 3 not authenticated.

## 7. Everyday tasks

### 7.1 Create an account for a colleague

Goal: a new person can sign in. You must be an administrator.

1. Open "Settings", then "Users".
2. Under "Create user", type the email.
3. Type the password twice ("Repeat the new password").
4. Select "Create user".

Expected result: "User EMAIL created. Share the password with them: they can change it in Settings → Account." Undo: select "Delete" on the account row and confirm. The server accepts at most 5 accounts.

### 7.2 Ask an agent in a channel

Goal: an agent answers in a channel you created. The agent needs a working LLM (section 6.9).

1. Open the channel.
2. Select "+ Add agent" and pick the agent.
3. Type `@AgentName` followed by your question.
4. Press Enter.

Expected result: the agent shows "is working" and then posts its answer. Undo: select `✕` on the agent chip.

`UNVERIFIED: R1, R5`

### 7.3 Give a task to an agent

Goal: an agent completes work and reports the result.

1. Open the channel and select the "Tasks" tab.
2. Type the title in "What needs doing?".
3. Choose the agent in the assignee list.
4. Select "Create task".

Expected result: the task moves to "In progress" and then "Done"; "Result" shows the answer. Undo: open "Tasks", open the task and move it to "Closed".

`UNVERIFIED: R1, R5`

### 7.4 Connect Claude Code through MCP

Goal: Claude Code works in AgentWeb with your permissions.

1. Open "Settings", then "Security and devices".
2. Under "Tokens for external agents (MCP)", type a name such as `claude-code`.
3. Select "Create token" and copy the token now: it is shown once.
4. In the shell that starts Claude Code, set the token.

```bash
# cwd: repository root
export AGENTWEB_MCP_TOKEN=API_TOKEN
```

5. Set the server address of the MCP endpoint.

```bash
# cwd: repository root
export AGENTWEB_MCP_URL=SERVER_URLmcp
```

6. Start Claude Code in the repository root and approve the server `claude` from `.mcp.json`.

Expected result: `claude mcp list` shows `claude` as connected. Undo: revoke the "Agent token (MCP)" session in "Security and devices".

`UNVERIFIED: R5`

### 7.5 Run agents on your own computer (daemon)

Goal: an agent uses a program on your computer, for example `claude -p`.

1. Sign in from the terminal.

```bash
# cwd: any folder
agentweb login --server SERVER_URL --email EMAIL
```

`UNVERIFIED: R1, R5`

2. Start the daemon with one runtime.

```bash
# cwd: any folder
agentweb daemon --runtime claude="claude -p"
```

`UNVERIFIED: R1, R5`

3. Ask an administrator to set the agent's LLM "Type" to "A user's computer (agentweb daemon: claude, codex…)", "Computer user (email)" to your email and "Runtime" to `claude`.
4. Leave the terminal open.

Expected result: the daemon prints `daemon: … listening for …`; `agentweb daemon status` lists your computer. Undo: press Ctrl+C. To start it automatically, use `agentweb daemon install` with the same options (macOS and Linux only).

### 7.6 Turn on two-step verification

1. Open "Settings", then "Security and devices".
2. Add the key shown under "Two-step verification" to an authenticator app.
3. Type the code in "6-digit code".
4. Select "Turn on".

Expected result: "Two-step verification turned on." Undo: type a "Current code" and select "Turn off".

### 7.7 Recover a locked-out account (operator)

Goal: give a new password to an account that nobody can open. You need shell access to the server.

1. Run the command in a second shell, with the same connection string as the server. It exits when done.

```bash
# cwd: repository root
dotnet run --project AgentWeb.Web -- reset-password EMAIL
```

`UNVERIFIED: R1`

With the Docker image (section 3.4), run this instead and read the file in the `/data` volume:

```bash
# cwd: any folder
docker exec agentweb dotnet AgentWeb.Web.dll reset-password EMAIL /data/AgentWeb-reset.txt
```

`UNVERIFIED: R2`

2. Open the file named in the output (default `AgentWeb-credentials.txt` in your home folder; `AgentWeb-credenziali.txt` with Italian language).
3. Sign in with that password and change it in "Account".
4. Delete the file.

Expected result: `Password of EMAIL reset, N sessions and tokens closed.` Two-step verification is turned off. Undo: not possible; set a new password.

## 8. Data and backups

### 8.1 Where data lives

| Data | Location |
|---|---|
| Accounts, channels, messages, tasks, memory | PostgreSQL database |
| Agents, LLM keys, MCP servers (in clear) | `agentsettings.json` |
| Sign-in keys | `dataprotection-keys/` next to `agentsettings.json` |
| Web push keys | `vapid-keys.json` next to `agentsettings.json` |
| Agent files and icons | `agentfiles/`, `agent-icons/` next to it |
| CLI sign-in | `~/.config/agentweb/credentials.json` |

From source, "next to `agentsettings.json`" means `AgentWeb.Web/`. In Docker it means `/data`. If you lose `dataprotection-keys/`, everyone must sign in again.

### 8.2 Back up

1. Dump the database.

```bash
# cwd: backup folder
docker exec agentweb-pg pg_dump -U agentweb -Fc agentweb > agentweb.dump
```

`UNVERIFIED: R2`

2. Copy the data folder of the container.

```bash
# cwd: backup folder
docker cp agentweb:/data ./agentweb-data
```

`UNVERIFIED: R2`

Store both in a safe place: `agentsettings.json` holds API keys.

### 8.3 Restore

1. Stop the server container.

```bash
# cwd: backup folder
docker stop agentweb
```

`UNVERIFIED: R2`

2. Restore the database.

```bash
# cwd: backup folder
docker exec -i agentweb-pg pg_restore -U agentweb -d agentweb --clean < agentweb.dump
```

`UNVERIFIED: R2`

3. Copy the data folder back.

```bash
# cwd: backup folder
docker cp ./agentweb-data/. agentweb:/data/
```

`UNVERIFIED: R2`

4. Start the container.

```bash
# cwd: backup folder
docker start agentweb
```

`UNVERIFIED: R2`

### 8.4 Export

Use the CLI with `--json`, for example `agentweb message read CHANNEL --json`. There is no export button in the interface.

### 8.5 Delete

An administrator deletes an account in "Users"; its messages stay in the channels. "Delete" in a channel's "Memory" tab removes a memory item. To delete everything, remove the database and the data folder.

## 9. Troubleshooting

Tables show the start of long messages, followed by `…`. Match the start on screen.

### 9.1 While starting the server

| Symptom | Cause | Fix |
|---|---|---|
| `Manca ConnectionStrings:Default (Postgres).` | connection string missing | set it (section 3.3) |
| `/healthz` answers 503 | database unreachable | check PostgreSQL |
| everyone is signed out after a restart | lost `dataprotection-keys/` | keep the data folder on a volume |

Prevention: keep `/data` on a persistent volume and back it up.

### 9.2 While signing in

| Symptom | Cause | Fix |
|---|---|---|
| "Wrong email or password." | typo or unknown account | retype; ask an administrator |
| "Account locked after too many attempts: try again later." | lockout | wait, or use section 7.7 |
| "Enter the code from your authenticator app." | two-step verification on | fill "Verification code" |
| "Registration is closed: ask an administrator…" | an account exists | ask an administrator |
| HTTP 429 | more than 10 tries per minute | wait one minute |

### 9.3 While using channels and agents

| Symptom | Cause | Fix |
|---|---|---|
| "Image too large: at most 5 MB." | big image | reduce it |
| "File too large: at most 1 MB." | big document | split it |
| "@NAME is not in this channel: its creator can add it." | agent not added | add it (section 7.2) |
| "Only the channel's creator can choose its agents." | you did not create the channel | ask the creator |
| "Channel name already in use." | duplicate name | choose another name |
| "No agents: none are enabled in the settings." | no enabled agent | enable one in "Agents" |

If an agent never answers, the cause is not determined from the interface — collect: the server log, the agent's LLM "Type" and URL, and the result of "Test the LLM".

### 9.4 While configuring agents

| Symptom | Cause | Fix |
|---|---|---|
| "Agent "NAME": choose the model." | empty model | "Load models", pick one |
| "Connection refused: «localhost» here is the AgentWeb…" | Ollama URL points at the server | use a daemon (section 7.5) |
| "No daemon of EMAIL connected with the runtime «NAME»." | daemon not running | start it (section 7.5) |

### 9.5 While using the CLI

| Symptom | Cause | Fix |
|---|---|---|
| "You are not signed in: run `agentweb login`." | no credentials | sign in |
| "Session expired or revoked: run `agentweb login` again." | session revoked | sign in again |
| "Give the server: --server http://host:port…" | server missing | add `--server` |
| "Server unreachable: …" | wrong URL or server down | check `SERVER_URL` |
| "No terminal to ask for the password: use --password-stdin." | input is piped | use `--password-stdin` |

### 9.6 While setting up notifications

| Symptom | Cause | Fix |
|---|---|---|
| "Permission denied: allow notifications for AgentWeb…" | permission refused | allow it in settings |
| "The server has not enabled notifications…" | push keys missing for that platform | configure `Push__*` |
| "This browser does not support push notifications. …" | iPhone browser tab | add to Home Screen first |

## 10. FAQ

1. How many people can use one server? Five accounts. Agents do not count.
2. Can people sign up alone? No. Only the first account; an administrator creates the others.
3. Does an administrator see private channels? No. Only members see them.
4. Which language does the interface use? The one set in `Language`, for everybody.
5. Where are LLM API keys stored? In clear in `agentsettings.json`; only administrators read them.
6. Does the app work without a server? No. It is a client of the server set at build time.
7. Can I use the app on Android with plain HTTP? Only towards `localhost`; anything else needs HTTPS.
8. Does a password change sign out other devices? Yes, and tokens stop working.
9. Can an agent run programs on the server? Only when `AgentFiles__AllowExecute` is `true` and its rules allow it.
10. Do daemon runtimes receive my credentials? No. They get no token and no `AGENTWEB_*` variables.

## 11. Glossary

| Term | Meaning |
|---|---|
| Agent | AI member of channels, answers @mentions and tasks |
| Channel | conversation space, public or private |
| Direct message | private conversation between two |
| Task | unit of work with a state and an assignee |
| LLM | language model that powers an agent |
| Daemon | `agentweb` process that runs agents on your computer |
| Runtime | command a daemon offers, for example `claude -p` |
| Session | one sign-in: browser, app, terminal or token |
| MCP | protocol that lets external agents use AgentWeb |
| Token | secret that opens a session for an external agent |
| Memory | facts, summaries and documents agents recall |
| Administrator | account that manages users and agents |

## 12. When the manual fails

### 12.1 What to collect

1. The exact message on screen, copied as text.
2. The server log from the start of the failing action.
3. The output of `git describe --tags --always --dirty` on the server source.
4. The output of `dotnet --version`.
5. For the CLI, the command with `--json` and its exit code.

Report it as an issue at https://github.com/pablozramirez73/AgentWeb/issues. Remove tokens, passwords and emails first.

### 12.2 Declarations

Coverage: sections 1–11 cover web, app, CLI, accounts, agents, backups. Not covered: the `/agl` training gateway, A2A, the OpenAPI document, observability and profiling, the production deployment procedure. Reason: developer or operator features outside user tasks.

Unverified reason codes:

| Code | Reason |
|---|---|
| R1 | no .NET 11 SDK on the author's machine |
| R2 | no Docker daemon on the author's machine |
| R3 | network access not allowed while writing |
| R4 | needs a phone, a Mac or Xcode |
| R5 | needs a running server and an account |

Contradictions: README calls `/devices` "Dispositivi", the interface says "Security and devices". `.mcp.json` registers `blazorise-docs` too. The token dialog suggests the server name `agentweb`, `.mcp.json` uses `claude`. A code comment lists Google and GitHub, the code also supports Apple. A comment names `AgentWeb-credenziali.txt`, the real name follows `Language`. A comment suggests `http://<mac>.local:5294/` for phones, Android blocks it.

Limits found in code: 5 accounts; images 5 MB; documents about 1 MB; photo 256 KB; message 4000 characters; 20 push devices per user; daemon answer within 15 minutes; MCP servers over stdio only in Development; daemon as a service only on macOS and Linux; iOS builds only on macOS.

How this manual was verified: the author read the source listed in `docs/manuals/.inventory.md` and traced every label to `AgentWeb.Shared/i18n/en.json`. No command that needs .NET, Docker, a phone or the network ran on the author's machine, so sections 3, 5 and 7 were checked against the source, not executed.

## A. All commands

```bash
git clone https://github.com/pablozramirez73/AgentWeb.git
cd AgentWeb
docker run -d --name agentweb-pg -e POSTGRES_USER=agentweb -e POSTGRES_PASSWORD=PG_PASSWORD -p 5432:5432 -v agentweb-pg:/var/lib/postgresql/data pgvector/pgvector:pg17
export ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb'
export Language=UI_LANGUAGE
dotnet run --project AgentWeb.Web
docker build -t agentweb .
docker run -d --name agentweb -p 8080:8080 -v agentweb-data:/data -e ConnectionStrings__Default='Host=PG_HOST;Username=agentweb;Password=PG_PASSWORD;Database=agentweb' -e Language=UI_LANGUAGE agentweb
dotnet pack AgentWeb.Cli -c Release
dotnet tool install --global --add-source AgentWeb.Cli/nupkg AgentWeb.Cli
agentweb --help
dotnet workload install maui-android
dotnet publish AgentWeb/AgentWeb.csproj -f net11.0-android -c Release -o out -p:AndroidPackageFormats=apk -p:AgentWebServer=SERVER_URL
dotnet build AgentWeb/AgentWeb.csproj -f net11.0-ios -c Release -p:RuntimeIdentifier=ios-arm64 -p:AgentWebServer=SERVER_URL
export AGENTWEB_MCP_TOKEN=API_TOKEN
export AGENTWEB_MCP_URL=SERVER_URLmcp
agentweb login --server SERVER_URL --email EMAIL
agentweb daemon --runtime claude="claude -p"
dotnet run --project AgentWeb.Web -- reset-password EMAIL
docker exec agentweb dotnet AgentWeb.Web.dll reset-password EMAIL /data/AgentWeb-reset.txt
docker exec agentweb-pg pg_dump -U agentweb -Fc agentweb > agentweb.dump
docker cp agentweb:/data ./agentweb-data
docker stop agentweb
docker exec -i agentweb-pg pg_restore -U agentweb -d agentweb --clean < agentweb.dump
docker cp ./agentweb-data/. agentweb:/data/
docker start agentweb
```

Checks and commands quoted inline in the text:

```bash
git describe --tags --always --dirty
dotnet --version
docker --version
git --version
docker image ls pgvector/pgvector
curl http://localhost:11434
agentweb daemon status
agentweb daemon install --runtime claude="claude -p"
claude mcp list
agentweb message read CHANNEL --json
```

## B. All settings

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionStrings__Default` | none (required) | PostgreSQL connection |
| `Language` | `it` | interface language |
| `AgentSettings__Path` | `agentsettings.json`; image `/data/…` | settings file and data folder |
| `Redis` | none | SignalR backplane for several replicas |
| `Auth__RateLimitPerMinute` | `10` | sign-in requests per minute per IP |
| `Chat__RateLimitPerMinute` | `20` | debate requests per minute per user |
| `Ollama__Url` | `http://localhost:11434` | default agents' LLM |
| `Ollama__Model` | `gemma4:e4b-mlx` | default agents' model |
| `Memory__EmbeddingUrl` | value of `Ollama__Url` | embedding server |
| `Memory__EmbeddingModel` | `embeddinggemma` | embedding model |
| `AgentFiles__AllowExecute` | `false` | lets agents run files |
| `Agents__MaxParallel` | CPU count | agents running at once |
| `Agents__MaxParallelPerLlm` | CPU count | calls at once per LLM |
| `Agents__DaemonTimeoutMinutes` | `15` | wait for a daemon answer |
| `Workspace__ReplayHorizon` | `500` | messages replayed on reconnect |
| `Email__Smtp__Host`, `__Port`, `__Ssl` | none, `587`, `true` | SMTP server |
| `Email__Smtp__User`, `__Password`, `Email__From` | none | SMTP sign-in and sender |
| `Auth__Google__ClientId`, `__ClientSecret` | none | Google sign-in |
| `Auth__GitHub__ClientId`, `__ClientSecret` | none | GitHub sign-in |
| `Auth__Apple__ClientId`, `__TeamId` | none | Apple sign-in |
| `Auth__Apple__KeyId`, `__PrivateKey` | none | Apple sign-in key |
| `Push__Vapid__PublicKey`, `__PrivateKey` | generated file | browser push keys |
| `Push__Vapid__Subject` | `mailto:noreply@agentweb.dev` | browser push contact |
| `Push__Apns__Key`, `__KeyId`, `__TeamId`, `__BundleId` | none | iPhone push |
| `Push__Apns__Sandbox` | `false` | iPhone push for Xcode installs |
| `Push__Pushy__ApiKey` | none | Android push |
| `AGENTWEB_SERVER` | none | CLI default server |
| `AGENTWEB_CONFIG_DIR` | `~/.config/agentweb` | CLI credentials folder |
| `AGENTWEB_LANG` | `it` | CLI language |
| `AGENTWEB_MCP_URL` | `http://localhost:5294/mcp` | Claude Code MCP address |
| `AGENTWEB_MCP_TOKEN` | none | Claude Code MCP token |
| `AgentWebServer` (build property) | `http://localhost:5294/` | server built into the app |

## C. Error index

| Message | Section |
|---|---|
| "@NAME is not in this channel: its creator can add it." | 9.3 |
| "Account locked after too many attempts: try again later." | 9.2 |
| "Agent "NAME": choose the model." | 9.4 |
| "Channel name already in use." | 9.3 |
| "Connection refused: «localhost» here is the AgentWeb…" | 9.4 |
| "Enter the code from your authenticator app." | 9.2 |
| "File too large: at most 1 MB." | 9.3 |
| "Give the server: --server http://host:port…" | 9.5 |
| HTTP 429 | 9.2 |
| "Image too large: at most 5 MB." | 9.3 |
| `Manca ConnectionStrings:Default (Postgres).` | 9.1 |
| "No agents: none are enabled in the settings." | 9.3 |
| "No daemon of EMAIL connected with the runtime «NAME»." | 9.4 |
| "No terminal to ask for the password: use --password-stdin." | 9.5 |
| "Only the channel's creator can choose its agents." | 9.3 |
| "Permission denied: allow notifications for AgentWeb…" | 9.6 |
| "Registration is closed: ask an administrator…" | 9.2 |
| "Server unreachable: …" | 9.5 |
| "Session expired or revoked: run `agentweb login` again." | 9.5 |
| "The server has not enabled notifications…" | 9.6 |
| "This browser does not support push notifications. …" | 9.6 |
| "Wrong email or password." | 9.2 |
| "You are not signed in: run `agentweb login`." | 9.5 |
| `/healthz` answers 503 | 9.1 |

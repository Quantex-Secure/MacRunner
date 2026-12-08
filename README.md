# MacRunner

Lets a Claude Code session on one computer send work to another: push a project folder to a Mac, run commands and
long builds there, hand a development task to Claude Code on the Mac, and pull the results back. No SSH and no
session to start by hand on the Mac.

It has two parts.

| Part | Runs on | What it is |
|---|---|---|
| `MacRunner.Agent` | the Mac (also Windows or Linux) | A small HTTPS service that runs commands inside workspace folders |
| `MacRunner.Mcp` | the PC | An MCP server that gives Claude Code the tools below |

## Tools Claude gets

| Tool | Use |
|---|---|
| `list_hosts` | Which machines are set up and reachable |
| `push_folder` | Copy a local project to a workspace on the host |
| `pull_folder` | Copy a workspace, or a folder in it, back |
| `run_command` | Run a command and wait up to about 100 seconds |
| `start_job` | Start a long command (an Xcode build) in the background |
| `delegate_task` | Give Claude Code on the host a task to carry out in a workspace |
| `job_status`, `list_jobs`, `stop_job` | Follow and control jobs |
| `xcode_info` | Xcode version, the project's schemes and the simulators on the host |
| `xcode_build` | Build a scheme in the background (simulator, unsigned by default) |
| `xcode_test` | Run a scheme's tests on a named simulator |
| `xcode_issues` | Only the errors, warnings and final result of a build or test job |
| `asc_request` | Call the App Store Connect API, signed on the host with the key kept there |

Claude Code does not need to be running on the Mac. Only `delegate_task` uses it, and that tool is optional.

Folders named `.git`, `bin`, `obj`, `build`, `DerivedData`, `node_modules`, `Pods`, `.build`, `.swiftpm`,
`xcuserdata`, `.vs` and `.idea` are never copied in either direction. Copies overwrite files of the same name and
never delete on the receiving side, except a push with `clean` set, which empties the workspace first.

## Set up

### 1. Install the agent on the Mac

Check the processor with `uname -m`: `arm64` needs the `agent-osx-arm64` build, `x86_64` needs `agent-osx-x64`.
Copy that folder to the Mac, then in Terminal:

```bash
cd <the copied folder>
bash install-agent.sh
```

The script installs to `~/MacRunner`, signs the binary locally (it is built on Windows and arrives unsigned),
registers a login service and prints the **agent fingerprint**. It takes an optional workspace folder; without
one it uses `/Volumes/External/MacRunner` when that volume exists, otherwise `~/.macrunner/workspaces`.
macOS may ask whether to allow incoming connections for MacRunner.Agent: allow it.

The agent runs only while that user is logged in, because Xcode signing and Claude Code need the login session.

### 2. Register the Mac on the PC

```powershell
.\MacRunner.Mcp.exe add-host mac https://<mac address>:7444 <agent fingerprint>
```

It prints the command to run on the Mac, which allows this PC:

```bash
~/MacRunner/MacRunner.Agent allow <pc fingerprint> <pc name>
```

### 3. Add the MCP server to Claude Code

```powershell
claude mcp add --scope user macrunner -- "C:\MacRunner\MacRunner.Mcp.exe"
```

New sessions then have the tools. Ask Claude to "list hosts" to check.

### 4. Optional: store an App Store Connect API key on the Mac

Create a key in App Store Connect (Users and Access, Integrations, App Store Connect API) with the lowest role
that does the job, download its `.p8` file to the Mac, and in Terminal on the Mac:

```bash
~/MacRunner/MacRunner.Agent asc-key set <key id> <issuer id> ~/Downloads/AuthKey_<key id>.p8
```

The agent keeps its own copy in `~/.macrunner/appstoreconnect`, readable only by that account, and uses it at
once. `asc-key show` names the stored key and `asc-key remove` deletes it. The key is typed in at the Mac and
never leaves it: no tool takes it as an argument and none returns it.

Claude then has two ways to use it:

- **`asc_request`** sends a path such as `/v1/builds?limit=5`. The agent signs the request and returns Apple's
  answer. GET, POST and PATCH are allowed; set `Agent:AppStoreConnectMethods` in `~/MacRunner/appsettings.json`
  to `GET` for read-only, or add `DELETE`. Each call is written to the agent log.
- **`appStoreConnectKey: true`** on `run_command`, `start_job`, `delegate_task` and `xcode_build` gives that
  one job the variables `ASC_KEY_ID`, `ASC_ISSUER_ID`, `ASC_KEY_PATH` and `API_PRIVATE_KEYS_DIR`, so
  `xcodebuild -allowProvisioningUpdates -authenticationKeyPath "$ASC_KEY_PATH" ...` and
  `xcrun altool --apiKey "$ASC_KEY_ID" --apiIssuer "$ASC_ISSUER_ID"` work.

`install-agent.sh` rewrites `appsettings.json`, so set `AppStoreConnectMethods` again after an upgrade. An upgrade
also re-signs the binary, so macOS asks again for access to the external drive and to Downloads; commands hang
with no output until someone clicks Allow on the Mac.

To upgrade the MCP server while sessions are open, publish to a new folder (the running `.exe` is locked) and
point `claude mcp add` at it.

## Security

The agent runs any command it is sent, as the user it runs under. Treat a certificate on its allow-list as a login
to that machine.

- **Both sides prove themselves.** Every connection is TLS with a client certificate. The agent accepts only
  certificates whose SHA-256 fingerprint is in `~/.macrunner/allowed.json`; the PC accepts only the agent
  certificate whose fingerprint it was given. Nothing relies on certificate authorities.
- **Keys stay put.** Each side makes its own key on first use and keeps it in a folder only that account can
  read (`~/.macrunner` on the Mac, `%USERPROFILE%\.macrunner` on the PC, or the folder named by `MACRUNNER_HOME`).
- **Files stay in the workspace.** Workspace names and sub-folders are checked, and an archive with a path that
  leads outside its workspace is refused. This limits file copies, not commands: a command can touch anything
  the account can.
- **Delegated tasks run unattended.** `delegate_task` starts Claude Code with permission to edit files and run
  commands without asking. Change `Agent:ClaudeCommand` in `~/MacRunner/appsettings.json` to tighten or loosen it.
- **The App Store Connect key is kept out of sight, not locked away.** It never passes through a conversation,
  a tool argument or the PC, `pull_folder` cannot reach its folder, and any job output line that holds part of
  it is replaced before it is stored. But jobs run as the same account that owns the file, so a command that
  sets out to read and disguise it can. Anyone on the allow-list can also act on App Store Connect with the
  key's role through `asc_request`. Give the key the lowest role that works, and revoke it in App Store Connect
  if a session misbehaves.
- **Keep it on your own network.** Do not forward port 7444 from the internet.
- Every request and every job is written to `~/Library/Logs/MacRunner/agent.log`.

Remove a computer with `MacRunner.Agent remove <fingerprint>`; it takes effect at once.

## Build

```powershell
dotnet build
dotnet test
dotnet publish src\MacRunner.Agent -c Release -r osx-arm64 --self-contained -p:PublishSingleFile=true -o publish\agent-osx-arm64
dotnet publish src\MacRunner.Mcp -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish\mcp
```

The tests start the real agent on a loopback port with throwaway certificates. They run on Windows; the agent has
not been exercised by them on macOS.

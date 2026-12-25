#!/bin/bash
# Installs the MacRunner agent for the current user and starts it at login.
#
#   ./install-agent.sh [workspace-root]     install or upgrade
#   ./install-agent.sh --uninstall          stop and remove the service (data and workspaces are kept)
#
# Run it from the folder that holds the MacRunner.Agent binary. It runs as a per-user LaunchAgent, not a
# system daemon, because Xcode signing and Claude Code both need the user's own login session and keychain.
set -euo pipefail

LABEL="net.macrunner.agent"
SOURCE="$(cd "$(dirname "$0")" && pwd)"
INSTALL="$HOME/MacRunner"
DATA="$HOME/.macrunner"
LOGS="$HOME/Library/Logs/MacRunner"
PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
DOMAIN="gui/$(id -u)"

launchctl bootout "$DOMAIN/$LABEL" 2>/dev/null || true

if [ "${1:-}" = "--uninstall" ]; then
    rm -f "$PLIST"
    echo "Agent stopped and removed from login. $INSTALL, $DATA and the workspaces were left in place."
    exit 0
fi

# The package holds a build for each kind of Mac; a folder published by hand holds just the one.
ARCH="$(uname -m)"
# A Terminal running under Rosetta says x86_64 on Apple Silicon.
if [ "$(sysctl -n hw.optional.arm64 2>/dev/null || true)" = 1 ]; then ARCH=arm64; fi
BINARY="$SOURCE/MacRunner.Agent-$ARCH"
if [ ! -f "$BINARY" ]; then BINARY="$SOURCE/MacRunner.Agent"; fi
if [ ! -f "$BINARY" ]; then
    echo "No MacRunner.Agent for this Mac ($ARCH) was found in $SOURCE." >&2
    exit 1
fi

DEFAULT_ROOT="$DATA/workspaces"
# An upgrade keeps the workspace folder the installed agent already uses.
if [ -f "$INSTALL/appsettings.json" ]; then
    SAVED_ROOT="$(sed -n 's/.*"WorkspaceRoot": *"\([^"]*\)".*/\1/p' "$INSTALL/appsettings.json" | head -n 1)"
    if [ -n "$SAVED_ROOT" ]; then DEFAULT_ROOT="$SAVED_ROOT"; fi
fi
ROOT="${1:-$DEFAULT_ROOT}"
case "$ROOT" in
    *\"*|*\\*) echo "The workspace root must not contain quotes or backslashes." >&2; exit 1 ;;
esac

mkdir -p "$INSTALL" "$LOGS" "$ROOT" "$HOME/Library/LaunchAgents"
mkdir -p "$DATA" && chmod 700 "$DATA"
if [ "$BINARY" != "$INSTALL/MacRunner.Agent" ]; then cp -f "$BINARY" "$INSTALL/MacRunner.Agent"; fi
if [ "$SOURCE" != "$INSTALL" ]; then cp -f "$SOURCE"/*.sh "$INSTALL"/; fi
chmod +x "$INSTALL/MacRunner.Agent"
xattr -dr com.apple.quarantine "$INSTALL" 2>/dev/null || true
# The binary is built on another machine and arrives unsigned; Apple Silicon will not run it without a signature.
codesign --force --sign - "$INSTALL/MacRunner.Agent"

cat > "$INSTALL/appsettings.json" <<EOF
{
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "Agent": { "Port": 7444, "DataPath": "$DATA", "WorkspaceRoot": "$ROOT" }
}
EOF

cat > "$PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$LABEL</string>
    <key>ProgramArguments</key><array><string>$INSTALL/MacRunner.Agent</string></array>
    <key>WorkingDirectory</key><string>$INSTALL</string>
    <key>RunAtLoad</key><true/>
    <key>KeepAlive</key><true/>
    <key>StandardOutPath</key><string>$LOGS/agent.log</string>
    <key>StandardErrorPath</key><string>$LOGS/agent.log</string>
</dict>
</plist>
EOF

launchctl bootstrap "$DOMAIN" "$PLIST"

for _ in 1 2 3 4 5 6 7 8 9 10; do
    [ -f "$DATA/agent.crt.pem" ] && break
    sleep 1
done
if [ ! -f "$DATA/agent.crt.pem" ]; then
    echo "The agent did not start. See $LOGS/agent.log" >&2
    exit 1
fi

FINGERPRINT="$(openssl x509 -in "$DATA/agent.crt.pem" -noout -fingerprint -sha256 | sed 's/.*=//; s/://g')"
echo "MacRunner agent is running on port 7444 and starts at login."
echo "Agent fingerprint: $FINGERPRINT"
echo "Workspaces:        $ROOT"
echo "Log:               $LOGS/agent.log"
echo "Allow the PC:      \"$INSTALL/MacRunner.Agent\" allow <pc fingerprint> <pc name>"

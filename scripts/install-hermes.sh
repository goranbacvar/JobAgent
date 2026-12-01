#!/bin/bash
# Hermes CLI Installation Script
# Run this on the deployment server to set up the Hermes CLI

set -e

echo "=== HermesOrchestrator: Installing Hermes CLI ==="

# Check OS
if [[ "$OSTYPE" == "linux-gnu"* ]]; then
    echo "Detected Linux"
    INSTALL_DIR="/usr/local/bin"
elif [[ "$OSTYPE" == "darwin"* ]]; then
    echo "Detected macOS"
    INSTALL_DIR="/usr/local/bin"
else
    echo "Unsupported OS: $OSTYPE"
    exit 1
fi

# Create workspace directory
WORKSPACE_DIR="/var/lib/hermes-orchestrator/workspaces"
sudo mkdir -p "$WORKSPACE_DIR"
sudo chmod 755 "$WORKSPACE_DIR"
echo "Created workspace directory: $WORKSPACE_DIR"

# Install Hermes CLI (adjust URL to actual Hermes CLI distribution)
HERMES_VERSION="${HERMES_VERSION:-latest}"
echo "Installing Hermes CLI version: $HERMES_VERSION"

# Placeholder — replace with actual Hermes CLI install command
# curl -fsSL https://get.hermes-agent.io/cli | bash
# Or download from GitHub releases:
# wget "https://github.com/hermes-agent/cli/releases/download/v${HERMES_VERSION}/hermes-linux-amd64"
# sudo mv hermes-linux-amd64 "$INSTALL_DIR/hermes"
# sudo chmod +x "$INSTALL_DIR/hermes"

echo "NOTE: Replace this script with actual Hermes CLI installation commands."
echo "Hermes CLI should be available as 'hermes' on the PATH."

# Verify
if command -v hermes &> /dev/null; then
    echo "Hermes CLI installed successfully: $(hermes --version)"
else
    echo "WARNING: Hermes CLI not found on PATH. Please install manually."
fi

echo "=== Installation Complete ==="
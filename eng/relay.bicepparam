using './relay.bicep'

param appName = readEnvironmentVariable('RELAY_APP_NAME')
param location = readEnvironmentVariable('RELAY_LOCATION')
param allowedGitHubUserIds = readEnvironmentVariable('RELAY_ALLOWED_GITHUB_USER_IDS', '')
param gitHubClientSecret = readEnvironmentVariable('RELAY_GITHUB_CLIENT_SECRET')
param previewHost = readEnvironmentVariable('RELAY_PREVIEW_HOST', '')
param terminalHost = readEnvironmentVariable('RELAY_TERMINAL_HOST', '')
param vaultUri = readEnvironmentVariable('RELAY_VAULT_URI', '')
param provisionVaultName = readEnvironmentVariable('RELAY_PROVISION_VAULT_NAME', '')
param sshImports = json(readEnvironmentVariable('RELAY_SSH_IMPORTS', '{}'))

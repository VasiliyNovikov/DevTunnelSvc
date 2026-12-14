using './relay.bicep'

param appName = readEnvironmentVariable('RELAY_APP_NAME')
param location = readEnvironmentVariable('RELAY_LOCATION')
param allowedGitHubUserIds = readEnvironmentVariable('RELAY_ALLOWED_GITHUB_USER_IDS', '')
param gitHubClientSecret = readEnvironmentVariable('RELAY_GITHUB_CLIENT_SECRET')

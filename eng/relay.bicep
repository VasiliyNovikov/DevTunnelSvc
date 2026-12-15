@description('Globally unique Linux App Service name.')
param appName string

@description('Comma-separated numeric GitHub user IDs, or * for all authenticated users. Empty or invalid denies everyone.')
param allowedGitHubUserIds string = ''

@secure()
@description('Client secret for the GitHub OAuth App registered for this relay.')
param gitHubClientSecret string

param location string = resourceGroup().location

@description('Optional distinct TLS-bound hostnames on this same Web App. Empty disables that viewer.')
param previewHost string = ''
param terminalHost string = ''
param vaultUri string = ''
param sshImports object = {}

var viewerHosts = filter([previewHost, terminalHost], value => !empty(value))
var importEntries = map(items(sshImports), (key, index) => {
  'Browser__Imports__${index}__Name': key.key
  'Browser__Imports__${index}__Owner': string(key.value.owner)
  'Browser__Imports__${index}__Version': string(key.value.version)
})
var importSettings = reduce(importEntries, {}, (current, entry) => union(current, entry))

resource plan 'Microsoft.Web/serverfarms@2024-11-01' = {
  name: '${appName}-plan'
  location: location
  kind: 'linux'
  sku: {
    name: 'B2'
    capacity: 1
  }
  properties: {
    reserved: true
  }
}

resource relay 'Microsoft.Web/sites@2024-11-01' = {
  name: appName
  location: location
  kind: 'app,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: plan.id
    clientAffinityEnabled: false
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|11.0'
      alwaysOn: true
      healthCheckPath: '/healthz'
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      scmMinTlsVersion: '1.2'
    }
  }
}

resource settings 'Microsoft.Web/sites/config@2024-11-01' = {
  name: 'appsettings'
  parent: relay
  properties: union(importSettings, {
    GitHub__ClientSecret: gitHubClientSecret
    RELAY_ALLOWED_GITHUB_USER_IDS: allowedGitHubUserIds
    AllowedHosts: join(concat([relay.properties.defaultHostName], viewerHosts), ';')
    Browser__DashboardHost: relay.properties.defaultHostName
    Browser__PreviewHost: previewHost
    Browser__TerminalHost: terminalHost
    Browser__VaultUri: vaultUri
    Browser__DataDirectory: '/home/data/devtunnelsvc-browser'
    ASPNETCORE_FORWARDEDHEADERS_ENABLED: 'true'
    WEBSITE_RUN_FROM_PACKAGE: '1'
  })
}

output origin string = 'https://${relay.properties.defaultHostName}'
output redirectUri string = 'https://${relay.properties.defaultHostName}/auth/github/callback'

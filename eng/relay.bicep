@description('Globally unique Linux App Service name.')
param appName string

@description('Comma-separated numeric GitHub user IDs, or * for all authenticated users. Empty or invalid denies everyone.')
param allowedGitHubUserIds string = ''

@secure()
@description('Client secret for the GitHub OAuth App registered for this relay.')
param gitHubClientSecret string

param location string = resourceGroup().location

@description('The dashboard hostname or another TLS-bound hostname on this Web App. Empty disables the viewer.')
param previewHost string = ''
param terminalHost string = ''
param vaultUri string = ''
@description('Only set during initial provisioning of a new dedicated vault. Normal deployments reuse vaultUri.')
param provisionVaultName string = ''
param sshImports object = {}

var viewerHosts = filter([previewHost, terminalHost], value => !empty(value))
var importEntries = map(items(sshImports), (key, index) => {
  'Browser__Imports__${index}__Name': key.key
  'Browser__Imports__${index}__Owner': string(key.value.owner)
  'Browser__Imports__${index}__Version': string(key.value.version)
})
var importSettings = reduce(importEntries, {}, (current, entry) => union(current, entry))

// Application Insights manages its own workspace; the deployer needs no workspace management role.
resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${appName}-insights'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
  }
}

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
  tags: {
    'hidden-link: /app-insights-resource-id': insights.id
  }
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

module sshVault 'relay-vault.bicep' = if (!empty(provisionVaultName)) {
  name: 'relay-ssh-vault'
  params: {
    appName: appName
    vaultName: provisionVaultName
    location: location
  }
  dependsOn: [relay]
}

resource settings 'Microsoft.Web/sites/config@2024-11-01' = {
  name: 'appsettings'
  parent: relay
  properties: union(importSettings, {
    GitHub__ClientSecret: gitHubClientSecret
    RELAY_ALLOWED_GITHUB_USER_IDS: allowedGitHubUserIds
    AllowedHosts: join(union([relay.properties.defaultHostName], viewerHosts), ';')
    Browser__DashboardHost: relay.properties.defaultHostName
    Browser__PreviewHost: previewHost
    Browser__TerminalHost: terminalHost
    Browser__VaultUri: empty(provisionVaultName) ? vaultUri : sshVault!.outputs.vaultUri
    Browser__DataDirectory: '/home/data/devtunnelsvc-browser'
    Tunnels__DataDirectory: '/home/data/devtunnelsvc-tunnels'
    WEBSITE_WARMUP_PATH: '/healthz'
    APPLICATIONINSIGHTS_CONNECTION_STRING: insights.properties.ConnectionString
    ASPNETCORE_FORWARDEDHEADERS_ENABLED: 'true'
    WEBSITE_RUN_FROM_PACKAGE: '1'
  })
}

output origin string = 'https://${relay.properties.defaultHostName}'
output redirectUri string = 'https://${relay.properties.defaultHostName}/auth/github/callback'
output insightsAppId string = insights.properties.AppId
output signingAssignment string = empty(provisionVaultName) ? '' : sshVault!.outputs.signingAssignment

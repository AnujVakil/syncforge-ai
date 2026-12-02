@description('Globally unique Azure Functions app name.')
param name string
param location string = resourceGroup().location
@description('Linux amd64 Functions v4 isolated-worker image accessible by the App Service runtime.')
param image string
@description('Existing RBAC-enabled Key Vault name in this resource group.')
param vaultName string
@description('Key Vault secret holding an Azure Storage connection string for host and application storage.')
param storageSecretName string = 'syncforge-storage'
@description('Key Vault secret holding a supported SQL Server or Azure SQL connection string.')
param sqlSecretName string = 'syncforge-sql'
@description('Resource ID of a delegated App Service integration subnet reachable by the worker.')
param subnetId string
@description('Existing resource ID of an Azure Monitor Log Analytics workspace.')
param workspaceId string

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: vaultName
}

resource insights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${name}-insights'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: workspaceId
    IngestionMode: 'LogAnalytics'
  }
}

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${name}-plan'
  location: location
  kind: 'elastic'
  sku: { name: 'EP1', tier: 'ElasticPremium', capacity: 1 }
  properties: { reserved: true }
}

resource worker 'Microsoft.Web/sites@2024-04-01' = {
  name: name
  location: location
  kind: 'functionapp,linux,container'
  identity: { type: 'SystemAssigned' }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    publicNetworkAccess: 'Disabled'
    virtualNetworkSubnetId: subnetId
    siteConfig: {
      linuxFxVersion: 'DOCKER|${image}'
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      alwaysOn: true
      appSettings: [
        { name: 'FUNCTIONS_EXTENSION_VERSION', value: '~4' }
        { name: 'FUNCTIONS_WORKER_RUNTIME', value: 'dotnet-isolated' }
        { name: 'WEBSITES_ENABLE_APP_SERVICE_STORAGE', value: 'false' }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: insights.properties.ConnectionString }
        { name: 'SftpSchedule', value: '0 */1 * * * *' }
        { name: 'AzureWebJobsStorage', value: '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/${storageSecretName})' }
        { name: 'ConnectionStrings__Sql', value: '@Microsoft.KeyVault(SecretUri=${vault.properties.vaultUri}secrets/${sqlSecretName})' }
      ]
    }
  }
}

resource secretAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, worker.id, 'key-vault-secrets-user')
  properties: {
    principalId: worker.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
  }
}

output functionAppName string = worker.name

// StreamForge on Azure: everything in one file, so you can read it top to bottom.
// Deploy:  az deployment group create -g rg-streamforge -f infra/main.bicep -p suffix=<5 letters> imageOwner=<github user>
//
// Cost: every service uses its free tier or a pay-per-use plan that a demo stays inside.
// Delete the resource group when you're done:  az group delete -n rg-streamforge --yes

@description('Short unique suffix, e.g. "k3x9q". Keeps global names (storage, Cosmos, …) unique.')
param suffix string
param location string = resourceGroup().location
param safetyLocation string = 'eastus'  // Content Safety isn't offered in every region

@description('GitHub user/org whose public GHCR images we run (ghcr.io/<owner>/streamforge-*).')
param imageOwner string = 'behindthetapstudio'
param imageTag string = 'latest'

@description('Cosmos DB free tier: one account per subscription. Set false if you already used it.')
param cosmosFreeTier bool = true

@description('Entra External ID app (Episode 10). Leave empty to use the demo sign-in.')
param entraInstance string = ''
param entraTenantId string = ''
param entraClientId string = ''

var name = 'streamforge'
var tags = { project: 'StreamForge', course: 'Behind the Tap' }

// ───────────────────────────── identity + monitoring (Episodes 15, 16) ─────────────────────────────

resource id 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-${name}-${suffix}'
  location: location
  tags: tags
}

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-${name}-${suffix}'
  location: location
  tags: tags
  properties: { sku: { name: 'PerGB2018' }, retentionInDays: 30, workspaceCapping: { dailyQuotaGb: 1 } }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-${name}-${suffix}'
  location: location
  kind: 'web'
  tags: tags
  properties: { Application_Type: 'web', WorkspaceResourceId: logs.id }
}

// ───────────────────────────── Blob Storage (Episodes 2, 6) ─────────────────────────────

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'st${name}${suffix}'
  location: location
  tags: tags
  sku: { name: 'Standard_LRS' }
  kind: 'StorageV2'
  properties: {
    allowBlobPublicAccess: true          // only the "media" container is public, and only for reading blobs
    allowSharedKeyAccess: false          // no account keys: identities and user-delegation SAS only
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
  properties: {
    // Browsers PUT uploads and fetch captions from another origin, so Blob needs CORS.
    cors: { corsRules: [ {
      allowedOrigins: [ '*' ]
      allowedMethods: [ 'GET', 'HEAD', 'PUT', 'OPTIONS' ]
      allowedHeaders: [ '*' ]
      exposedHeaders: [ '*' ]
      maxAgeInSeconds: 3600
    } ] }
  }
}

resource uploads 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'uploads'
  properties: { publicAccess: 'None' }
}

resource media 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'media'
  properties: { publicAccess: 'Blob' }
}

resource deployments 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'function-deployments'
  properties: { publicAccess: 'None' }
}

// ───────────────────────────── Cosmos DB (Episode 7) ─────────────────────────────

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: 'cosmos-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    enableFreeTier: cosmosFreeTier       // 1000 RU/s + 25 GB free, forever
    disableLocalAuth: true               // Entra ID only
    locations: [ { locationName: location, failoverPriority: 0 } ]
    consistencyPolicy: { defaultConsistencyLevel: 'Session' }
  }
}

resource cosmosDb 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: cosmos
  name: 'streamforge'
  properties: {
    resource: { id: 'streamforge' }
    options: { throughput: 1000 }        // shared by all containers = exactly the free allowance
  }
}

var cosmosContainers = [
  { name: 'videos', key: '/id' }
  { name: 'comments', key: '/VideoId' }
  { name: 'live', key: '/id' }
]

resource containers 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = [for c in cosmosContainers: {
  parent: cosmosDb
  name: c.name
  properties: { resource: { id: c.name, partitionKey: { paths: [ c.key ], kind: 'Hash' } } }
}]

// ───────────────────────────── Service Bus (Episode 5) ─────────────────────────────

resource bus 'Microsoft.ServiceBus/namespaces@2022-10-01-preview' = {
  name: 'sb-${name}-${suffix}'
  location: location
  tags: tags
  sku: { name: 'Basic', tier: 'Basic' }  // queues only, about $0.05 per million operations
  properties: { disableLocalAuth: true }
}

resource queues 'Microsoft.ServiceBus/namespaces/queues@2022-10-01-preview' = [for q in [ 'video-uploaded', 'transcode', 'transcode-done' ]: {
  parent: bus
  name: q
  properties: { maxDeliveryCount: 3, lockDuration: q == 'transcode' ? 'PT5M' : 'PT1M' }
}]

// ───────────────────────────── AI services (Episodes 8, 9, 11) ─────────────────────────────

resource speech 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'speech-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'SpeechServices'
  sku: { name: 'F0' }                    // 5 audio hours a month free
  properties: { customSubDomainName: 'speech-${name}-${suffix}', disableLocalAuth: true, publicNetworkAccess: 'Enabled' }
}

resource safety 'Microsoft.CognitiveServices/accounts@2024-10-01' = {
  name: 'safety-${name}-${suffix}'
  location: safetyLocation
  tags: tags
  kind: 'ContentSafety'
  sku: { name: 'F0' }                    // 5,000 text + 5,000 image checks a month free
  properties: { customSubDomainName: 'safety-${name}-${suffix}', disableLocalAuth: true, publicNetworkAccess: 'Enabled' }
}

resource search 'Microsoft.Search/searchServices@2023-11-01' = {
  name: 'srch-${name}-${suffix}'
  location: location
  tags: tags
  sku: { name: 'free' }                  // one free service per subscription
  properties: { authOptions: { aadOrApiKey: { aadAuthFailureMode: 'http401WithBearerChallenge' } } }
}

// ───────────────────────────── Web PubSub (Episode 13) ─────────────────────────────

resource pubsub 'Microsoft.SignalRService/webPubSub@2024-03-01' = {
  name: 'wps-${name}-${suffix}'
  location: location
  tags: tags
  sku: { name: 'Free_F1', capacity: 1 }  // 20 connections, 20,000 messages a day
  properties: { disableLocalAuth: true }
}

// ───────────────────────────── Key Vault (Episode 15) ─────────────────────────────

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: 'kv-sf-${suffix}'
  location: location
  tags: tags
  properties: {
    tenantId: subscription().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
  }
}

// ───────────────────────────── Container Apps (Episodes 4, 12) ─────────────────────────────

// RTMP is plain TCP, and Container Apps only exposes extra TCP ports in an environment on your own VNet.
// A VNet itself is free.
resource vnet 'Microsoft.Network/virtualNetworks@2024-01-01' = {
  name: 'vnet-${name}-${suffix}'
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: [ '10.40.0.0/16' ] }
    subnets: [ {
      name: 'apps'
      properties: {
        addressPrefix: '10.40.0.0/23'
        delegations: [ { name: 'apps', properties: { serviceName: 'Microsoft.App/environments' } } ]
      }
    } ]
  }
}

resource env 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: 'cae-${name}-${suffix}'
  location: location
  tags: tags
  properties: {
    vnetConfiguration: { infrastructureSubnetId: vnet.properties.subnets[0].id, internal: false }
    workloadProfiles: [ { name: 'Consumption', workloadProfileType: 'Consumption' } ]
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: { customerId: logs.properties.customerId, sharedKey: logs.listKeys().primarySharedKey }
    }
  }
}

var image = 'ghcr.io/${imageOwner}/streamforge'
var common = [
  { name: 'AZURE_CLIENT_ID', value: id.properties.clientId }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
]

// The live server: RTMP in on 1935 (TCP), HLS out over HTTPS.
resource live 'Microsoft.App/containerApps@2024-10-02-preview' = {
  name: 'ca-sf-live'
  location: location
  tags: tags
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: {
      ingress: {
        external: true
        targetPort: 8888
        transport: 'http'
        additionalPortMappings: [ { external: true, targetPort: 1935, exposedPort: 1935 } ]
      }
    }
    template: {
      containers: [ {
        name: 'mediamtx'
        image: '${image}-live:${imageTag}'
        resources: { cpu: json('0.5'), memory: '1Gi' }
        env: [
          { name: 'MTX_AUTHHTTPADDRESS', value: 'http://ca-sf-api/live/auth' }
          { name: 'API_URL', value: 'http://ca-sf-api' }
        ]
      } ]
      scale: { minReplicas: 1, maxReplicas: 1 }   // exactly one: OBS and viewers must hit the same server, and RTMP (TCP) can't wake a scaled-to-zero app
    }
  }
}

resource api 'Microsoft.App/containerApps@2024-10-02-preview' = {
  name: 'ca-sf-api'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${id.id}': {} } }
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: { ingress: { external: false, targetPort: 8080, transport: 'http' } }   // internal only
    template: {
      containers: [ {
        name: 'api'
        image: '${image}-api:${imageTag}'
        resources: { cpu: json('0.5'), memory: '1Gi' }
        env: concat(common, [
          { name: 'Cosmos__Endpoint', value: cosmos.properties.documentEndpoint }
          { name: 'Storage__BlobUrl', value: storage.properties.primaryEndpoints.blob }
          { name: 'ServiceBus__Namespace', value: '${bus.name}.servicebus.windows.net' }
          { name: 'Search__Endpoint', value: 'https://${search.name}.search.windows.net' }
          { name: 'WebPubSub__Endpoint', value: 'https://${pubsub.properties.hostName}' }
          { name: 'KeyVault__Uri', value: vault.properties.vaultUri }
          { name: 'Live__RtmpUrl', value: 'rtmp://${live.properties.configuration.ingress.fqdn}:1935/live' }
          { name: 'Live__PlaybackBase', value: 'https://${live.properties.configuration.ingress.fqdn}/live' }
        ])
        probes: [ { type: 'Readiness', httpGet: { path: '/health', port: 8080 }, initialDelaySeconds: 5 } ]
      } ]
      scale: { minReplicas: 0, maxReplicas: 2 }
    }
  }
  dependsOn: [ storageRole, busRole, speechRole, safetyRole, searchRoles, pubsubRole, vaultRole, cosmosRole ]
}

resource web 'Microsoft.App/containerApps@2024-10-02-preview' = {
  name: 'ca-sf-web'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${id.id}': {} } }
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'   // sticky sessions only work with one active revision
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        stickySessions: { affinity: 'sticky' }   // Blazor Server keeps a live connection per browser tab
      }
    }
    template: {
      containers: [ {
        name: 'web'
        image: '${image}-web:${imageTag}'
        resources: { cpu: json('0.5'), memory: '1Gi' }
        env: concat(common, [
          { name: 'Services__Api', value: 'http://ca-sf-api' }
          { name: 'Demo__AllowDemoSignIn', value: empty(entraClientId) ? 'true' : 'false' }
          { name: 'AzureAd__Instance', value: entraInstance }
          { name: 'AzureAd__TenantId', value: entraTenantId }
          { name: 'AzureAd__ClientId', value: entraClientId }
        ])
      } ]
      scale: { minReplicas: 0, maxReplicas: 1 }
    }
  }
}

// The transcoder: an event-driven job. KEDA watches the "transcode" queue; one message → one execution.
resource transcoder 'Microsoft.App/jobs@2024-10-02-preview' = {
  name: 'caj-sf-transcode'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${id.id}': {} } }
  properties: {
    environmentId: env.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Event'
      replicaTimeout: 1800
      replicaRetryLimit: 1
      eventTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
        scale: {
          minExecutions: 0
          maxExecutions: 3
          pollingInterval: 10
          rules: [ {
            name: 'transcode-queue'
            type: 'azure-servicebus'
            metadata: { queueName: 'transcode', namespace: bus.name, messageCount: '1' }
            identity: id.id                     // KEDA reads the queue length with our managed identity
          } ]
        }
      }
    }
    template: {
      containers: [ {
        name: 'transcoder'
        image: '${image}-transcoder:${imageTag}'
        resources: { cpu: json('2'), memory: '4Gi' }
        env: concat(common, [
          { name: 'Storage__BlobUrl', value: storage.properties.primaryEndpoints.blob }
          { name: 'ServiceBus__Namespace', value: '${bus.name}.servicebus.windows.net' }
        ])
      } ]
    }
  }
  dependsOn: [ storageRole, busRole, speechRole, safetyRole, searchRoles, pubsubRole, vaultRole, cosmosRole ]
}

// ───────────────────────────── Durable Functions (Episode 5) ─────────────────────────────

resource plan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: 'plan-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'functionapp'
  sku: { name: 'FC1', tier: 'FlexConsumption' }
  properties: { reserved: true }
}

resource functions 'Microsoft.Web/sites@2024-04-01' = {
  name: 'func-${name}-${suffix}'
  location: location
  tags: tags
  kind: 'functionapp,linux'
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${id.id}': {} } }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    functionAppConfig: {
      deployment: { storage: {
        type: 'blobContainer'
        value: '${storage.properties.primaryEndpoints.blob}function-deployments'
        authentication: { type: 'UserAssignedIdentity', userAssignedIdentityResourceId: id.id }
      } }
      scaleAndConcurrency: { maximumInstanceCount: 40, instanceMemoryMB: 2048 }
      runtime: { name: 'dotnet-isolated', version: '10.0' }
    }
    siteConfig: {
      appSettings: [
        { name: 'AzureWebJobsStorage__accountName', value: storage.name }
        { name: 'AzureWebJobsStorage__credential', value: 'managedidentity' }
        { name: 'AzureWebJobsStorage__clientId', value: id.properties.clientId }
        { name: 'ServiceBus__fullyQualifiedNamespace', value: '${bus.name}.servicebus.windows.net' }
        { name: 'ServiceBus__credential', value: 'managedidentity' }
        { name: 'ServiceBus__clientId', value: id.properties.clientId }
        { name: 'AZURE_CLIENT_ID', value: id.properties.clientId }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
        { name: 'Cosmos__Endpoint', value: cosmos.properties.documentEndpoint }
        { name: 'Storage__BlobUrl', value: storage.properties.primaryEndpoints.blob }
        { name: 'Speech__Endpoint', value: speech.properties.endpoint }
        { name: 'ContentSafety__Endpoint', value: safety.properties.endpoint }
        { name: 'Search__Endpoint', value: 'https://${search.name}.search.windows.net' }
      ]
    }
  }
  dependsOn: [ storageRole, busRole, speechRole, safetyRole, searchRoles, cosmosRole, deployments ]
}

// ───────────────────────────── who may do what (Episode 15) ─────────────────────────────

var principal = id.properties.principalId
var storageRoles = [
  'b7e6dc6d-f1e8-4753-8033-0f276bb0955b'   // Storage Blob Data Owner (uploads, media, user-delegation SAS)
  '974c5e8b-45b9-4653-ba55-5f855dd0fb88'   // Storage Queue Data Contributor (Durable Functions)
  '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'   // Storage Table Data Contributor (Durable Functions)
]

resource storageRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for r in storageRoles: {
  scope: storage
  name: guid(storage.id, id.id, r)
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', r) }
}]

resource busRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: bus
  name: guid(bus.id, id.id, 'sb-owner')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '090c5cfd-751d-490a-894a-3ce6f1109419') }
}

resource speechRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: speech
  name: guid(speech.id, id.id, 'cog-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a97b65f3-24c7-4388-baec-2e87135dc908') }
}

resource safetyRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: safety
  name: guid(safety.id, id.id, 'cog-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'a97b65f3-24c7-4388-baec-2e87135dc908') }
}

resource searchRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for r in [ '8ebe5a00-799e-43f5-93ac-243d3dce84a7', '7ca78c08-252a-4471-8644-bb5ff32d4ba0' ]: {
  scope: search
  name: guid(search.id, id.id, r)
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', r) }
}]

resource pubsubRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: pubsub
  name: guid(pubsub.id, id.id, 'wps-owner')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '12cf5a90-567b-43ae-8102-96cf46c7d9b4') }
}

resource vaultRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, id.id, 'kv-secrets-user')
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6') }
}

// Cosmos DB data access uses its own role system (built-in "Data Contributor").
resource cosmosRole 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-11-15' = {
  parent: cosmos
  name: guid(cosmos.id, id.id, 'data-contributor')
  properties: {
    principalId: principal
    roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002'
    scope: cosmos.id
  }
}

output webUrl string = 'https://${web.properties.configuration.ingress.fqdn}'
output liveHost string = live.properties.configuration.ingress.fqdn
output functionApp string = functions.name
output storageAccount string = storage.name
output transcoderJob string = transcoder.name
output searchService string = search.name

@description('Globally unique Container App name.')
param appName string

@description('Immutable container image reference, preferably pinned by digest.')
param containerImage string

@description('Microsoft Entra authority, for example https://login.microsoftonline.com/<tenant-id>/v2.0.')
param entraAuthority string

@description('API audience configured on the Entra application registration.')
param entraAudience string

@secure()
@description('Connection string to the existing Azure SQL database used by the platform.')
param platformSqlConnectionString string

@secure()
@description('OpenTelemetry Collector endpoint. Configure collector auth and TLS for production.')
param otlpEndpoint string

param location string = resourceGroup().location
param containerPort int = 8080
param minReplicas int = 1
param maxReplicas int = 3

var environmentName = '${appName}-env'
var logWorkspaceName = '${appName}-logs'

resource logWorkspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logWorkspaceName
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: environmentName
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logWorkspace.properties.customerId
        sharedKey: logWorkspace.listKeys().primarySharedKey
      }
    }
  }
}

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: containerPort
        transport: 'http'
        allowInsecure: false
      }
      secrets: [
        {
          name: 'platform-sql'
          value: platformSqlConnectionString
        }
        {
          name: 'otlp-endpoint'
          value: otlpEndpoint
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'control-plane'
          image: containerImage
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: [
            {
              name: 'ASPNETCORE_URLS'
              value: 'http://+:${containerPort}'
            }
            {
              name: 'Auth__DevHeaders'
              value: 'false'
            }
            {
              name: 'Auth__Entra__Enabled'
              value: 'true'
            }
            {
              name: 'Auth__Entra__Authority'
              value: entraAuthority
            }
            {
              name: 'Auth__Entra__Audience'
              value: entraAudience
            }
            {
              name: 'Persistence__Provider'
              value: 'SqlServer'
            }
            {
              name: 'ConnectionStrings__Platform'
              secretRef: 'platform-sql'
            }
            {
              name: 'OpenTelemetry__Otlp__Enabled'
              value: 'true'
            }
            {
              name: 'OpenTelemetry__Otlp__Endpoint'
              secretRef: 'otlp-endpoint'
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
      }
    }
  }
}

output appUrl string = 'https://${api.properties.configuration.ingress.fqdn}'

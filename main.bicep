@description('Azure region for resources')
param location string = resourceGroup().location

@description('VM admin username')
param adminUsername string = 'azureuser'

@description('SSH public key for VM access')
param sshPublicKey string = ''

@description('Domain name for HTTPS (optional, leave empty to use IP)')
param domainName string = ''

@description('VM size (B1s = free tier eligible)')
param vmSize string = 'Standard_B1s'

@description('Ubuntu version')
param ubuntuVersion string = '22_04-lts-gen2'

@description('Resource name prefix')
param namePrefix string = 'feenqr'

@description('Storage account SKU')
param storageSku string = 'Standard_LRS'

@description('File share quota in GB')
param fileShareQuota int = 50

// Derived names
var vmName = '${namePrefix}-vm'
var nicName = '${namePrefix}-nic'
var nsgName = '${namePrefix}-nsg'
var pipName = '${namePrefix}-pip'
var vnetName = '${namePrefix}-vnet'
var subnetName = '${namePrefix}-subnet'
var storageAccountName = '${uniqueString(resourceGroup().id, namePrefix)}'
var fileShareName = '${namePrefix}-data'
var logAnalyticsWorkspaceName = '${namePrefix}-logs'

// Tags
var tags = {
  project: 'FeenQR'
  environment: 'production'
  managedBy: 'bicep'
  owner: adminUsername
}

// ─────────────────────────────────────────────────────────────────────────────
// Network Security Group
// ─────────────────────────────────────────────────────────────────────────────
resource nsg 'Microsoft.Network/networkSecurityGroups@2023-09-01' = {
  name: nsgName
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'SSH'
        properties: {
          priority: 100
          protocol: 'Tcp'
          access: 'Allow'
          direction: 'Inbound'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '22'
        }
      }
      {
        name: 'HTTP'
        properties: {
          priority: 110
          protocol: 'Tcp'
          access: 'Allow'
          direction: 'Inbound'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '80'
        }
      }
      {
        name: 'HTTPS'
        properties: {
          priority: 120
          protocol: 'Tcp'
          access: 'Allow'
          direction: 'Inbound'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '443'
        }
      }
      {
        name: 'AppPort'
        properties: {
          priority: 130
          protocol: 'Tcp'
          access: 'Allow'
          direction: 'Inbound'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '8080'
        }
      }
    ]
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// Virtual Network & Subnet
// ─────────────────────────────────────────────────────────────────────────────
resource vnet 'Microsoft.Network/virtualNetworks@2023-09-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [
        '10.0.0.0/16'
      ]
    }
    subnets: [
      {
        name: subnetName
        properties: {
          addressPrefix: '10.0.0.0/24'
          networkSecurityGroup: {
            id: nsg.id
          }
        }
      }
    ]
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// Public IP Address
// ─────────────────────────────────────────────────────────────────────────────
resource pip 'Microsoft.Network/publicIPAddresses@2023-09-01' = {
  name: pipName
  location: location
  tags: tags
  sku: {
    name: 'Standard'
    tier: 'Regional'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
    dnsSettings: {
      domainNameLabel: '${namePrefix}-${uniqueString(resourceGroup().id)}'
    }
    idleTimeoutInMinutes: 10
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// Network Interface
// ─────────────────────────────────────────────────────────────────────────────
resource nic 'Microsoft.Network/networkInterfaces@2023-09-01' = {
  name: nicName
  location: location
  tags: tags
  properties: {
    ipConfigurations: [
      {
        name: 'ipconfig1'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: {
            id: '${vnet.id}/subnets/${subnetName}'
          }
          publicIPAddress: {
            id: pip.id
          }
        }
      }
    ]
    networkSecurityGroup: {
      id: nsg.id
    }
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// Storage Account (for Azure Files)
// ─────────────────────────────────────────────────────────────────────────────
resource storageAccount 'Microsoft.Storage/storageAccounts@2023-01-01' = {
  name: storageAccountName
  location: location
  tags: tags
  sku: {
    name: storageSku
  }
  kind: 'StorageV2'
  properties: {
    accessTier: 'Hot'
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    networkAcls: {
      defaultAction: 'Allow'
      bypass: 'AzureServices'
    }
    supportsHttpsTrafficOnly: true
  }
}

resource fileServices 'Microsoft.Storage/storageAccounts/fileServices@2023-01-01' = {
  parent: storageAccount
  name: 'default'
}

resource fileShare 'Microsoft.Storage/storageAccounts/fileServices/shares@2023-01-01' = {
  parent: fileServices
  name: fileShareName
  properties: {
    shareQuota: fileShareQuota
    accessTier: 'TransactionOptimized'
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// Log Analytics Workspace (for monitoring)
// ─────────────────────────────────────────────────────────────────────────────
resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2022-10-01' = {
  name: logAnalyticsWorkspaceName
  location: location
  tags: tags
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
    features: {
      enableLogAccessUsingOnlyResourcePermissions: true
    }
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// Virtual Machine
// ─────────────────────────────────────────────────────────────────────────────
resource vm 'Microsoft.Compute/virtualMachines@2023-09-01' = {
  name: vmName
  location: location
  tags: tags
  zones: [
    '1'
  ]
  properties: {
    hardwareProfile: {
      vmSize: vmSize
    }
    storageProfile: {
      imageReference: {
        publisher: 'Canonical'
        offer: '0001-com-ubuntu-server-jammy'
        sku: ubuntuVersion
        version: 'latest'
      }
      osDisk: {
        name: '${vmName}-osdisk'
        createOption: 'FromImage'
        managedDisk: {
          storageAccountType: 'Standard_LRS'
        }
        deleteOption: 'Delete'
        diskSizeGB: 30
      }
    }
    osProfile: {
      computerName: vmName
      adminUsername: adminUsername
      linuxConfiguration: {
        disablePasswordAuthentication: true
        ssh: {
          publicKeys: [
            {
              path: '/home/${adminUsername}/.ssh/authorized_keys'
              keyData: sshPublicKey != '' ? sshPublicKey : 'PLACEHOLDER_REPLACE_ME'
            }
          ]
        }
      }
      customData: base64(vmCustomData)
    }
    networkProfile: {
      networkInterfaces: [
        {
          id: nic.id
          properties: {
            primary: true
            deleteOption: 'Delete'
          }
        }
      ]
    }
    diagnosticsProfile: {
      bootDiagnostics: {
        enabled: true
        storageUri: 'https://${storageAccountName}.blob.core.windows.net/'
      }
    }
  }
}

// ─────────────────────────────────────────────────────────────────────────────
// VM Custom Data (cloud-init)
// ─────────────────────────────────────────────────────────────────────────────
var vmCustomData = '''
#cloud-config
package_update: true
package_upgrade: true

packages:
  - docker.io
  - docker-compose-v2
  - cifs-utils
  - curl
  - git
  - htop
  - jq
  - unzip

write_files:
  - path: /etc/docker/daemon.json
    content: |
      {
        "log-driver": "json-file",
        "log-opts": {
          "max-size": "10m",
          "max-file": "3"
        },
        "storage-driver": "overlay2"
      }
    owner: root:root
    permissions: '0644'

runcmd:
  - systemctl enable docker
  - systemctl start docker
  - usermod -aG docker ${adminUsername}
  - mkdir -p /mnt/feenqr-data
  - echo "//${storageAccountName}.file.core.windows.net/${fileShareName} /mnt/feenqr-data cifs vers=3.0,username=${storageAccountName},password=${storageAccount.listKeys().keys[0].value},dir_mode=0777,file_mode=0777,serverino,mfsymlinks,actimeo=30 0 0" >> /etc/fstab
  - mount -a
  - mkdir -p /mnt/feenqr-data/{logs,uploads,qdrant_storage,cache}
  - chown -R ${adminUsername}:${adminUsername} /mnt/feenqr-data
'''

// ─────────────────────────────────────────────────────────────────────────────
// Outputs
// ─────────────────────────────────────────────────────────────────────────────
output vmPublicIp string = pip.properties.dnsSettings.fqdn
output vmPublicIpAddress string = pip.properties.ipAddress
output vmFqdn string = pip.properties.dnsSettings.fqdn
output storageAccountName string = storageAccountName
output fileShareName string = fileShareName
output storageAccountKey string = storageAccount.listKeys().keys[0].value
output sshCommand string = 'ssh ${adminUsername}@${pip.properties.dnsSettings.fqdn}'
output mountCommand string = 'sudo mount -t cifs //${storageAccountName}.file.core.windows.net/${fileShareName} /mnt/feenqr-data -o vers=3.0,username=${storageAccountName},password=${storageAccount.listKeys().keys[0].value},dir_mode=0777,file_mode=0777,serverino,mfsymlinks,actimeo=30'

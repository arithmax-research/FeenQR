# FeenQR Azure Deployment Guide

Complete guide to deploying FeenQR on Azure using the **Free Tier (12 months)** with a **Standard_B1s VM**.

---

## 🎯 Architecture Overview

```
┌─────────────────────────────────────────────────────────────────┐
│  Azure Free Tier Resources                                      │
│  ┌───────────────────────────────────────────────────────────┐  │
│  │  Standard_B1s VM (1 vCPU, 1 GB RAM, 30 GB SSD)           │  │
│  │  ─────────────────────────────────────────────────────   │  │
│  │  Docker + docker-compose                                  │  │
│  │  ┌─────────────┐ ┌──────────┐ ┌─────────────────────┐   │  │
│  │  │ feenqr-web  │ │ qdrant   │ │ caddy (HTTPS)       │   │  │
│  │  │ :8080       │ │ :6333/34 │ │ :80/443             │   │  │
│  │  └─────────────┘ └──────────┘ └─────────────────────┘   │  │
│  └───────────────────────────────────────────────────────────┘  │
│  ┌───────────────────────────────────────────────────────────┐  │
│  │  Azure Files Share (50 GB) - Persistent Storage          │  │
│  │  /mnt/feenqr-data/{logs,uploads,qdrant_storage,cache}    │  │
│  └───────────────────────────────────────────────────────────┘  │
│  ┌───────────────────────────────────────────────────────────┐  │
│  │  Network: VNet, NSG (SSH, HTTP, HTTPS, 8080), Public IP  │  │
│  └───────────────────────────────────────────────────────────┘  │
└─────────────────────────────────────────────────────────────────┘
```

**Monthly Cost: $0** (within free tier limits)

---

## 📋 Prerequisites

1. **Azure CLI** installed and authenticated (`az login`)
2. **SSH key pair** (`~/.ssh/id_rsa` and `~/.ssh/id_rsa.pub`)
3. **GitHub repository** with this code (for CI/CD)
4. **Domain name** (optional, for HTTPS with Let's Encrypt)

---

## 🤖 Automated Deployment (GitHub Actions)

### 1. Create Azure Service Principal
```bash
az ad sp create-for-rbac \
  --name "feenqr-github-deploy" \
  --role Contributor \
  --scopes /subscriptions/<subscription-id> \
  --sdk-auth
```
Save the JSON output.

### 2. Add GitHub Repository Secrets
Go to **Settings → Secrets and variables → Actions** and add:

| Secret | Value |
|---|---|
| `AZURE_CLIENT_ID` | `appId` from SP JSON |
| `AZURE_TENANT_ID` | `tenant` from SP JSON |
| `AZURE_SUBSCRIPTION_ID` | `subscriptionId` from SP JSON |
| `AZURE_CREDENTIALS` | **Full JSON** from SP output |
| `SSH_PRIVATE_KEY` | Contents of `~/.ssh/id_rsa` |
| `SSH_PUBLIC_KEY` | Contents of `~/.ssh/id_rsa.pub` |
| `DOMAIN` | Your domain (optional) |

### 3. Trigger Deployment
- Push to `main` branch, OR
- Go to **Actions → Deploy FeenQR to Azure VM → Run workflow**

---

## 🔧 Configuration

### Environment Variables (prod-appsettings.json)
The `prod-appsettings.json` is copied to the VM as `appsettings.json`. Update it with your production API keys before deploying.

**Required API Keys:**
- `DeepSeek:ApiKey`
- `OpenAI:ApiKey`
- `Telegram:BotToken`
- `Binance:ApiKey` / `SecretKey`
- `Alpaca:ApiKey` / `SecretKey`
- `Polygon:ApiKey`
- `YouTube:ApiKey`
- `GoogleSearch:ApiKey` / `SearchEngineId`
- `NewsApi:ApiKey`

### VPN (Optional)
For YouTube transcript access from restricted regions:
1. Get ProtonVPN OpenVPN config
2. Place `feenqr.ovpn` and `auth.txt` in `./vpn/` directory
3. Deploy with `VPN_ENABLED=true` (handled in docker-compose.vpn.yml)

---

## 📁 File Structure

```
FeenQR/
├── main.bicep                 # Azure infrastructure (VM, Storage, Network)
├── deploy.sh                  # Application deployment script
├── docker-compose.yml         # Base Docker Compose
├── docker-compose.prod.yml    # Production overrides (Azure Files mounts)
├── docker-compose.vpn.yml     # Optional VPN override
├── Makefile                   # Convenience commands
├── prod-appsettings.json      # Production config template
├── caddy/
│   └── Caddyfile             # Reverse proxy config (templated)
├── .github/workflows/
│   └── deploy.yml            # GitHub Actions CI/CD
└── README.DEPLOY.md          # This file
```

---

## 🛠️ Makefile Commands

```bash
make help              # Show all commands
make deploy            # Full deployment (infra + app)
make deploy-infra      # Only infrastructure
make deploy-app        # Only application (set VM_HOST)
make status            # Check deployment status
make logs              # View app logs (set VM_HOST)
make ssh               # SSH into VM (set VM_HOST)
make restart           # Restart containers (set VM_HOST)
make update            # Git pull + rebuild (set VM_HOST)
make destroy           # Delete all resources
make costs             # Show cost breakdown
make validate          # Validate Bicep template
make quick-deploy      # Auto-detect outputs and deploy

---

## 🔍 Monitoring & Troubleshooting

### Check Service Health
```bash
ssh azureuser@$VM_HOST "docker compose -f ~/FeenQR/docker-compose.yml -f ~/FeenQR/docker-compose.prod.yml ps"
```

### View Logs
```bash
# All services
ssh azureuser@$VM_HOST "docker compose -f ~/FeenQR/docker-compose.yml -f ~/FeenQR/docker-compose.prod.yml logs -f"

# Specific service
ssh azureuser@$VM_HOST "docker compose -f ~/FeenQR/docker-compose.yml -f ~/FeenQR/docker-compose.prod.yml logs -f feenqr-web"
```

### Common Issues

| Issue | Solution |
|---|---|
| VM not accessible | Wait for cloud-init (2-3 min), check NSG rules |
| Docker permission denied | Log out/in after cloud-init, or run `newgrp docker` |
| Azure Files mount failed | Check storage account key, network access |
| Qdrant unhealthy | Check `/mnt/feenqr-data/qdrant_storage` permissions |
| HTTPS not working | Verify domain DNS points to VM public IP |
| Out of memory | B1s has 1GB - reduce container limits in docker-compose.prod.yml |

### Resource Usage
```bash
ssh azureuser@$VM_HOST "docker stats --no-stream"
```

---

## 💰 Free Tier Limits Tracking

| Resource | Free Limit | FeenQR Usage | Headroom |
|---|---|---|---|
| B1s VM Hours | 750/mo | 730/mo | 20 hrs |
| Storage (Files) | 100 GB | ~10 GB | 90 GB |
| Network Egress | 15 GB | ~5-10 GB | 5-10 GB |
| Public IP Hours | 1,500/mo | 730/mo | 770 hrs |
| Load Balancer | 750 hrs | 0 (using Caddy) | 750 hrs |

---

## 🔒 Security Checklist

- [ ] SSH key authentication only (password disabled)
- [ ] NSG allows only 22, 80, 443, 8080
- [ ] Storage account: HTTPS only, no public blob access
- [ ] API keys in `appsettings.json` (not in code)
- [ ] Caddy auto-HTTPS with Let's Encrypt (if domain provided)
- [ ] Container resource limits set
- [ ] Log rotation configured (10MB max, 3 files)

---

## 📈 Scaling Beyond Free Tier

When free tier expires or you need more resources:

| Upgrade | Cost (est.) | When |
|---|---|---|
| **B2s** (2 vCPU, 4 GB) | ~$30/mo | Need more RAM for Qdrant |
| **B4ms** (4 vCPU, 16 GB) | ~$120/mo | Heavy ML workloads |
| **Premium SSD** | +$15/mo | Better disk I/O |
| **Azure Container Apps** | Pay-per-use | Microservices architecture |
| **Azure Kubernetes (AKS)** | ~$70/mo+ | Enterprise scale |

---

## 🆘 Support

- **Deployment Issues**: Check GitHub Actions logs
- **Application Errors**: `make logs VM_HOST=<fqdn>`
- **Infrastructure Issues**: Azure Portal → Resource Group → Deployments
- **Free Tier Billing**: Azure Portal → Cost Management

---

## 📝 License

MIT License - See [LICENSE](LICENSE) for details.
```

**Example with variables:**
```bash
make deploy RESOURCE_GROUP=my-rg LOCATION=westus2 DOMAIN=app.example.com
make logs VM_HOST=feenqr-xxx.eastus.cloudapp.azure.com
```
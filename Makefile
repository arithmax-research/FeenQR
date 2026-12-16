# FeenQR Deployment Makefile
# Usage: make <target>
# GitHub Actions → Hetzner (Production): https://feenqr.arithmaxresearch.tech/
# Local manual → Azure (Dev): https://feenqr.arithmaxresearch.tech/

# ─── Azure Configuration (Dev - Manual) ──────────────────────────────────────────
AZURE_RESOURCE_GROUP ?= feenqr-rg
AZURE_LOCATION ?= southafricanorth
AZURE_VM_SIZE ?= Standard_B2ts_v2
AZURE_NAME_PREFIX ?= feenqr-dev
AZURE_DOMAIN ?= feenqr.arithmaxresearch.tech
AZURE_SSH_KEY ?= ~/.ssh/id_ed25519
AZURE_ADMIN_USER ?= azureuser

# ─── Hetzner Configuration (Production - GitHub Actions) ─────────────────────────
HETZNER_HOST ?= 46.225.55.214
HETZNER_USER ?= root
HETZNER_DOMAIN ?= feenqr.arithmaxresearch.tech
HETZNER_REMOTE_DIR ?= /root/codechest/FeenQR
HETZNER_CONTAINER ?= feenqr-web
HETZNER_SSH_KEY ?= ~/.ssh/hetzner_ed25519

# Derived values
BICEP_FILE = main.bicep
AZURE_DEPLOY_SCRIPT = deploy.sh
HETZNER_DEPLOY_SCRIPT = deploy-hetzner.sh

.PHONY: help deploy-azure deploy-hetzner status-azure status-hetzner logs-azure logs-hetzner ssh-azure ssh-hetzner destroy-azure costs

help: ## Show this help
	@echo "FeenQR Deployment Commands"
	@echo ""
	@echo "Usage: make <target> [VAR=value]"
	@echo ""
	@echo "GitHub Actions (Production):"
	@echo "  ✅ Auto-deploys to Hetzner on push to main"
	@echo "  🌐 Production: https://feenqr.arithmaxresearch.tech/"
	@echo ""
	@echo "Local Manual (Dev/Testing):"
	@echo "  🧪 Deploy to Azure: make deploy-azure"
	@echo "  🌐 Dev: https://feenqr.arithmaxresearch.tech/"
	@echo ""
	@echo "Targets:"
	@grep -E '^[a-zA-Z_-]+:.*?## .*$$' $(MAKEFILE_LIST) | awk 'BEGIN {FS = ":.*?## "}; {printf "  \033[36m%-25s\033[0m %s\n", $$1, $$2}'
	@echo ""
	@echo "Azure Variables (override as needed):"
	@echo "  AZURE_RESOURCE_GROUP=$(AZURE_RESOURCE_GROUP)"
	@echo "  AZURE_LOCATION=$(AZURE_LOCATION)"
	@echo "  AZURE_VM_SIZE=$(AZURE_VM_SIZE)"
	@echo "  AZURE_DOMAIN=$(AZURE_DOMAIN)"
	@echo "  AZURE_SSH_KEY=$(AZURE_SSH_KEY)"
	@echo ""
	@echo "Hetzner Variables:"
	@echo "  HETZNER_HOST=$(HETZNER_HOST)"
	@echo "  HETZNER_DOMAIN=$(HETZNER_DOMAIN)"
	@echo "  HETZNER_REMOTE_DIR=$(HETZNER_REMOTE_DIR)"
	@echo "  HETZNER_SSH_KEY=$(HETZNER_SSH_KEY)"

# ─── Azure Deployment (Dev/Testing - Manual) ─────────────────────────────────────
deploy-azure: ## Deploy to Azure (dev) - infrastructure + application
	@echo "🚀 Deploying FeenQR to Azure (dev)..."
	@$(MAKE) azure-infra
	@$(MAKE) azure-app

azure-infra: ## Deploy only Azure infrastructure (Bicep)
	@echo "📦 Deploying Azure infrastructure (dev)..."
	az group create --name $(AZURE_RESOURCE_GROUP) --location $(AZURE_LOCATION) -o table
	az deployment group create \
	  --resource-group $(AZURE_RESOURCE_GROUP) \
	  --template-file $(BICEP_FILE) \
	  --parameters \
	    adminUsername=$(AZURE_ADMIN_USER) \
	    sshPublicKey="$(shell cat $(AZURE_SSH_KEY).pub 2>/dev/null || echo '')" \
	    domainName=$(AZURE_DOMAIN) \
	    vmSize=$(AZURE_VM_SIZE) \
	    namePrefix=$(AZURE_NAME_PREFIX) \
	  -o table
	@$(MAKE) azure-get-outputs

azure-get-outputs: ## Get Azure deployment outputs
	@echo "📋 Azure deployment outputs:"
	@az deployment group show -g $(AZURE_RESOURCE_GROUP) -n $(AZURE_NAME_PREFIX) --query "properties.outputs" -o table 2>/dev/null || \
	az deployment group list -g $(AZURE_RESOURCE_GROUP) --query "[?contains(name, '$(AZURE_NAME_PREFIX)')].properties.outputs" -o table

azure-app: ## Deploy only Azure application (requires VM_HOST)
	@if [ -z "$(VM_HOST)" ]; then \
		echo "❌ VM_HOST not set. Run 'make azure-get-outputs' first or set VM_HOST=<fqdn>"; \
		exit 1; \
	fi
	@echo "📦 Deploying Azure application to $(VM_HOST)..."
	./$(AZURE_DEPLOY_SCRIPT) $(VM_HOST) $(AZURE_DOMAIN)

azure-quick-deploy: ## Quick Azure deploy with auto-detected outputs
	@$(MAKE) azure-infra
	@sleep 30
	@VM_FQDN=$$(az deployment group show -g $(AZURE_RESOURCE_GROUP) -n $(AZURE_NAME_PREFIX) --query "properties.outputs.vmFqdn.value" -o tsv 2>/dev/null || \
	  az deployment group list -g $(AZURE_RESOURCE_GROUP) --query "[?contains(name, '$(AZURE_NAME_PREFIX)')].properties.outputs.vmFqdn.value" -o tsv | tail -1); \
	echo "VM FQDN: $$VM_FQDN"; \
	$(MAKE) azure-app VM_HOST=$$VM_FQDN

destroy-azure: ## Destroy all Azure resources
	@echo "🗑️  Destroying Azure resources in $(AZURE_RESOURCE_GROUP)..."
	@read -p "Are you sure? Type 'yes' to confirm: " confirm && [ "$$confirm" = "yes" ]
	az group delete --name $(AZURE_RESOURCE_GROUP) --yes --no-wait
	@echo "Deletion initiated. Check Azure portal for status."

status-azure: ## Check Azure deployment status
	@echo "📊 Azure Resource Group: $(AZURE_RESOURCE_GROUP)"
	@az group show -n $(AZURE_RESOURCE_GROUP) -o table 2>/dev/null || echo "Resource group not found"
	@echo ""
	@echo "📦 Azure Deployments:"
	@az deployment group list -g $(AZURE_RESOURCE_GROUP) -o table 2>/dev/null || echo "No deployments"
	@echo ""
	@echo "🖥️  Azure VM Status:"
	@az vm list -g $(AZURE_RESOURCE_GROUP) -d -o table 2>/dev/null || echo "No VMs"

logs-azure: ## View Azure application logs (requires VM_HOST)
	@if [ -z "$(VM_HOST)" ]; then \
		echo "❌ VM_HOST not set"; exit 1; \
	fi
	ssh -i $(AZURE_SSH_KEY) $(AZURE_ADMIN_USER)@$(VM_HOST) \
	  "docker compose -f ~/FeenQR/docker-compose.yml -f ~/FeenQR/docker-compose.prod.yml logs -f --tail=100"

ssh-azure: ## SSH into Azure VM (requires VM_HOST)
	@if [ -z "$(VM_HOST)" ]; then \
		echo "❌ VM_HOST not set"; exit 1; \
	fi
	ssh -i $(AZURE_SSH_KEY) $(AZURE_ADMIN_USER)@$(VM_HOST)

restart-azure: ## Restart Azure application containers (requires VM_HOST)
	@if [ -z "$(VM_HOST)" ]; then \
		echo "❌ VM_HOST not set"; exit 1; \
	fi
	ssh -i $(AZURE_SSH_KEY) $(AZURE_ADMIN_USER)@$(VM_HOST) \
	  "cd ~/FeenQR && docker compose -f docker-compose.yml -f docker-compose.prod.yml restart"

update-azure: ## Update Azure application code and restart (requires VM_HOST)
	@if [ -z "$(VM_HOST)" ]; then \
		echo "❌ VM_HOST not set"; exit 1; \
	fi
	ssh -i $(AZURE_SSH_KEY) $(AZURE_ADMIN_USER)@$(VM_HOST) \
	  "cd ~/FeenQR && git pull && docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d --build"

# ─── Hetzner Deployment (Production - GitHub Actions) ────────────────────────────
deploy-hetzner: ## Deploy to Hetzner (production) using incremental hot-swap
	@echo "🚀 Deploying FeenQR to Hetzner (production)..."
	@if [ ! -f "$(HETZNER_SSH_KEY)" ]; then \
		echo "❌ Hetzner SSH key not found at $(HETZNER_SSH_KEY)"; \
		exit 1; \
	fi
	chmod +x $(HETZNER_DEPLOY_SCRIPT)
	SSH_HOST=$(HETZNER_HOST) \
	SSH_USER=$(HETZNER_USER) \
	SSH_KEY=$(HETZNER_SSH_KEY) \
	REMOTE_DIR=$(HETZNER_REMOTE_DIR) \
	CONTAINER=$(HETZNER_CONTAINER) \
	DOMAIN=$(HETZNER_DOMAIN) \
	PROXY_NETWORK=caddy-central_proxy \
	./$(HETZNER_DEPLOY_SCRIPT)

deploy-hetzner-rebuild: ## Full rebuild on Hetzner (slower, cleaner)
	@echo "🔨 Full rebuild on Hetzner..."
	SSH_HOST=$(HETZNER_HOST) \
	SSH_USER=$(HETZNER_USER) \
	SSH_KEY=$(HETZNER_SSH_KEY) \
	REMOTE_DIR=$(HETZNER_REMOTE_DIR) \
	CONTAINER=$(HETZNER_CONTAINER) \
	DOMAIN=$(HETZNER_DOMAIN) \
	PROXY_NETWORK=caddy-central_proxy \
	./$(HETZNER_DEPLOY_SCRIPT) --rebuild

deploy-hetzner-dry-run: ## Show what would be deployed to Hetzner (dry run)
	SSH_HOST=$(HETZNER_HOST) \
	SSH_USER=$(HETZNER_USER) \
	SSH_KEY=$(HETZNER_SSH_KEY) \
	REMOTE_DIR=$(HETZNER_REMOTE_DIR) \
	CONTAINER=$(HETZNER_CONTAINER) \
	DOMAIN=$(HETZNER_DOMAIN) \
	PROXY_NETWORK=caddy-central_proxy \
	./$(HETZNER_DEPLOY_SCRIPT) --dry-run

status-hetzner: ## Check Hetzner deployment status
	@echo "📊 Hetzner Status:"
	@ssh -i $(HETZNER_SSH_KEY) $(HETZNER_USER)@$(HETZNER_HOST) \
	  "docker compose -f $(HETZNER_REMOTE_DIR)/docker-compose.yml ps" 2>/dev/null || echo "Cannot connect to Hetzner"

logs-hetzner: ## View Hetzner application logs
	ssh -i $(HETZNER_SSH_KEY) $(HETZNER_USER)@$(HETZNER_HOST) \
	  "docker logs -f $(HETZNER_CONTAINER) --tail=100" 2>/dev/null || echo "Cannot connect to Hetzner"

ssh-hetzner: ## SSH into Hetzner server
	ssh -i $(HETZNER_SSH_KEY) $(HETZNER_USER)@$(HETZNER_HOST)

# ─── Costs & Validation ────────────────────────────────────────────────────────
costs: ## Show estimated monthly costs for both platforms
	@echo "💰 Estimated Monthly Costs"
	@echo ""
	@echo "┌─────────────────────────────────────────────────────────────────────┐"
	@echo "│  AZURE (Dev) - Free Tier (12 months)                               │"
	@echo "├─────────────────────────────────────────────────────────────────────┤"
	@echo "│  Standard_B1s VM (750 hrs):     FREE (within free tier)            │"
	@echo "│  30 GB OS Disk (LRS):           FREE (within free tier)            │"
	@echo "│  Public IP (Standard):          FREE (within free tier)            │"
	@echo "│  Storage Account (50 GB Files): FREE (within 100 GB free tier)     │"
	@echo "│  Network Egress (~10 GB):       FREE (within 15 GB free tier)      │"
	@echo "│  TOTAL AZURE:                   $0.00/month (within free tier)       │"
	@echo "├─────────────────────────────────────────────────────────────────────┤"
	@echo "│  HETZNER (Production) - Current                                  │"
	@echo "├─────────────────────────────────────────────────────────────────────┤"
	@echo "│  CX22 (2 vCPU, 4 GB RAM):       ~€4.50/month (~$5)               │"
	@echo "│  40 GB NVMe SSD:                Included                           │"
	@echo "│  20 TB Traffic:                 Included                           │"
	@echo "│  TOTAL HETZNER:                 ~€4.50/month (~$5)               │"
	@echo "└─────────────────────────────────────────────────────────────────────┘"
	@echo ""
	@echo "⚠️  After Azure free tier expires:"
	@echo "  B1s VM: ~$30/month"
	@echo "  Storage: ~$5/month per 50 GB"
	@echo "  Network: ~$0.087/GB"

validate: ## Validate Bicep template
	az bicep build --file $(BICEP_FILE) --stdout

lint: ## Lint shell scripts
	shellcheck $(AZURE_DEPLOY_SCRIPT) $(HETZNER_DEPLOY_SCRIPT) || true

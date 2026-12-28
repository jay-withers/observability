# Resolved by name, not remote state: a plan where the platform isn't applied fails here.
data "azurerm_container_app_environment" "platform" {
  name                = var.platform_environment_name
  resource_group_name = var.platform_resource_group_name
}

data "azurerm_log_analytics_workspace" "platform" {
  name                = var.platform_workspace_name
  resource_group_name = var.platform_resource_group_name
}

data "azurerm_client_config" "current" {}

# Created by github-repos along with the pipeline identity's grants on it.
data "azurerm_resource_group" "this" {
  name = local.names.resource_group
}

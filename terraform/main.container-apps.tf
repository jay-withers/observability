resource "azurerm_container_app" "this" {
  name                         = local.names.container_app
  container_app_environment_id = data.azurerm_container_app_environment.platform.id
  resource_group_name          = data.azurerm_resource_group.this.name
  revision_mode                = "Single"

  # The shared environment is Consumption-only; stated so a plan doesn't propose clearing it.
  workload_profile_name = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.this.id]
  }

  # `make deploy` maps it to APP_PASSCODE.
  secret {
    name  = "passcode"
    value = random_password.passcode.result
  }

  # `make deploy` maps it to MCP_TOKEN, so it must be applied before that deploy.
  secret {
    name  = "mcp-token"
    value = random_password.mcp_token.result
  }

  # `make deploy` maps it to SESSION_KEY.
  secret {
    name  = local.session_key_secret
    value = random_password.session_key.result
  }

  ingress {
    external_enabled = true
    target_port      = local.target_port
    transport        = "auto"

    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    # Opened a few times a week, and alerting lives in Azure Monitor, so a cold start is fine.
    min_replicas               = 0
    max_replicas               = 1
    cooldown_period_in_seconds = 900

    container {
      name   = "obsview"
      image  = local.image
      cpu    = local.container_cpu
      memory = local.container_memory

      # Only for the first revision's placeholder image; `make deploy` sets the real env.
      env {
        name  = "PORT"
        value = tostring(local.target_port)
      }

      # /readyz reaches Log Analytics: as the readiness probe a slow workspace would hide the error page.
      liveness_probe {
        transport               = "HTTP"
        port                    = local.target_port
        path                    = "/healthz"
        initial_delay           = 5
        interval_seconds        = 30
        timeout                 = 5
        failure_count_threshold = 3
      }

      readiness_probe {
        transport               = "HTTP"
        port                    = local.target_port
        path                    = "/healthz"
        interval_seconds        = 10
        timeout                 = 5
        failure_count_threshold = 3
        success_count_threshold = 1
      }
    }
  }

  tags = local.tags

  # `make deploy` owns the image and env (it sets IMAGE_TAG), else every plan would show drift.
  lifecycle {
    ignore_changes = [
      template[0].container[0].image,
      template[0].container[0].env,
    ]
  }

  # So the first page load after the first apply can already query the workspace.
  depends_on = [azurerm_role_assignment.workspace_reader]
}

# The certificate lands in the platform's resource group, which cd-terraform can't write: apply it locally.
# Both DNS records must resolve before apply (`make dns` prints them).
resource "azurerm_container_app_environment_managed_certificate" "this" {
  count = var.custom_domain_name != "" ? 1 : 0

  name                         = replace(var.custom_domain_name, ".", "-")
  container_app_environment_id = data.azurerm_container_app_environment.platform.id
  subject_name                 = var.custom_domain_name
  domain_control_validation    = "CNAME"

  # Azure needs the hostname registered on an app before it issues the certificate.
  depends_on = [azurerm_container_app_custom_domain.this]
}

resource "azurerm_container_app_custom_domain" "this" {
  count = var.custom_domain_name != "" ? 1 : 0

  name                     = var.custom_domain_name
  container_app_id         = azurerm_container_app.this.id
  certificate_binding_type = "Disabled"

  # Certificate id deliberately unset: a managed certificate's id 400s the plan (azurerm#25788).
  # The provider can't finish the bind (#27362), so `make bind-domain` follows any apply that
  # recreates either resource; ignoring both stops plans reverting it to `Disabled`.
  lifecycle {
    ignore_changes = [certificate_binding_type, container_app_environment_certificate_id]
  }
}

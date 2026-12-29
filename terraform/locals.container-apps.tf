locals {
  # A placeholder: Terraform only needs an image to create the app, and ignores it after that.
  # `latest` is safe: it is used only at create, and dev-containers never prunes it.
  image = "ghcr.io/jay-withers/dev-containers/placeholder:latest"

  target_port = 8000

  # The smallest combination Container Apps accepts.
  container_cpu    = 0.25
  container_memory = "0.5Gi"

  session_key_secret = "session-key"

  # The smoke test uses the default URL, so a deploy never depends on the certificate being bound.
  default_url = "https://${local.names.container_app}.${data.azurerm_container_app_environment.platform.default_domain}"
  public_url  = var.custom_domain_name != "" ? "https://${var.custom_domain_name}" : local.default_url
}

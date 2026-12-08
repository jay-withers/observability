locals {
  # Resource names, written out rather than taken from the archived
  # Azure/naming/azurerm registry module. Each is that module's formula
  # (0.4.4, no prefix): `<abbreviation>-<project>-<environment>`, cut to the
  # resource's length limit, so every name is byte-identical to the one the
  # module gave. Both parts are validated non-empty, so nothing needs the
  # module's `compact`.
  name_suffix = "${var.project_name}-${var.environment}"

  names = {
    container_app          = substr("ca-${local.name_suffix}", 0, 32)
    resource_group         = substr("rg-${local.name_suffix}", 0, 90)
    user_assigned_identity = substr("uai-${local.name_suffix}", 0, 128)
  }
}

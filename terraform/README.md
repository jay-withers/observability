# Terraform module

<!-- BEGIN_TF_DOCS -->
## Requirements

| Name | Version |
| ---- | ------- |
| <a name="requirement_terraform"></a> [terraform](#requirement\_terraform) | >= 1.9 |
| <a name="requirement_azurerm"></a> [azurerm](#requirement\_azurerm) | ~> 5.0 |
| <a name="requirement_random"></a> [random](#requirement\_random) | ~> 3.0 |

## Providers

| Name | Version |
| ---- | ------- |
| <a name="provider_azurerm"></a> [azurerm](#provider\_azurerm) | ~> 5.0 |
| <a name="provider_random"></a> [random](#provider\_random) | ~> 3.0 |

## Modules

No modules.

## Resources

| Name | Type |
| ---- | ---- |
| [azurerm_container_app.this](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/resources/container_app) | resource |
| [azurerm_container_app_custom_domain.this](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/resources/container_app_custom_domain) | resource |
| [azurerm_container_app_environment_managed_certificate.this](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/resources/container_app_environment_managed_certificate) | resource |
| [azurerm_role_assignment.workspace_reader](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/resources/role_assignment) | resource |
| [azurerm_user_assigned_identity.this](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/resources/user_assigned_identity) | resource |
| [random_password.mcp_token](https://registry.terraform.io/providers/hashicorp/random/latest/docs/resources/password) | resource |
| [random_password.passcode](https://registry.terraform.io/providers/hashicorp/random/latest/docs/resources/password) | resource |
| [random_password.session_key](https://registry.terraform.io/providers/hashicorp/random/latest/docs/resources/password) | resource |
| [azurerm_client_config.current](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/data-sources/client_config) | data source |
| [azurerm_container_app_environment.platform](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/data-sources/container_app_environment) | data source |
| [azurerm_log_analytics_workspace.platform](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/data-sources/log_analytics_workspace) | data source |
| [azurerm_resource_group.this](https://registry.terraform.io/providers/hashicorp/azurerm/latest/docs/data-sources/resource_group) | data source |

## Inputs

| Name | Description | Type | Default | Required |
| ---- | ----------- | ---- | ------- | :------: |
| <a name="input_administrator_object_id"></a> [administrator\_object\_id](#input\_administrator\_object\_id) | Entra object ID of the owner, who may always sign in with Microsoft. Not committed, though cd-terraform prints it in its logs: CI reads it from the TF\_VAR\_ADMINISTRATOR\_OBJECT\_ID variable github-repos sets on the `dev` environment; a local plan needs TF\_VAR\_administrator\_object\_id exported. | `string` | n/a | yes |
| <a name="input_custom_domain_name"></a> [custom\_domain\_name](#input\_custom\_domain\_name) | Hostname to bind to obsview with a free Azure-managed certificate, e.g. `observability.jaywithers.uk`. Empty creates neither the certificate nor the binding, and obsview is reached only on the default `*.azurecontainerapps.io` URL. The CNAME (to that default FQDN) and the `asuid.<label>` TXT record (holding `custom_domain_verification_id`) must already resolve before apply, because Azure validates both during issuance — `make dns` prints them. | `string` | `""` | no |
| <a name="input_environment"></a> [environment](#input\_environment) | Deployment environment. Drives resource naming, and selects which shared platform environment obsview runs on. | `string` | n/a | yes |
| <a name="input_microsoft_client_id"></a> [microsoft\_client\_id](#input\_microsoft\_client\_id) | Client ID of the Microsoft app registration, which the commands from `make microsoft-sign-in` create. Empty hides the button, leaving the passcode. | `string` | `""` | no |
| <a name="input_microsoft_guest_object_ids"></a> [microsoft\_guest\_object\_ids](#input\_microsoft\_guest\_object\_ids) | Entra object IDs of the people besides the owner who may sign in with Microsoft. Not committed: CI reads it from the TF\_VAR\_MICROSOFT\_GUEST\_OBJECT\_IDS variable, set by hand on the `dev` environment. cd-terraform prints that variable in public Actions logs, so leave it unset until the shared workflow takes it as a secret. Without TF\_VAR\_microsoft\_guest\_object\_ids exported, a local run empties the list. | `list(string)` | `[]` | no |
| <a name="input_platform_environment_name"></a> [platform\_environment\_name](#input\_platform\_environment\_name) | Name of the shared Container Apps environment obsview runs on. | `string` | `"cae-platform-dev"` | no |
| <a name="input_platform_resource_group_name"></a> [platform\_resource\_group\_name](#input\_platform\_resource\_group\_name) | Resource group holding the shared Container Apps environment and workspace (jay-withers/azure-container-apps). | `string` | `"rg-platform-dev"` | no |
| <a name="input_platform_workspace_name"></a> [platform\_workspace\_name](#input\_platform\_workspace\_name) | Name of the shared Log Analytics workspace obsview reads, which holds Deployments\_CL and OpsEvents\_CL. | `string` | `"log-platform-dev"` | no |
| <a name="input_project_name"></a> [project\_name](#input\_project\_name) | Name included in every resource name here. | `string` | `"observability"` | no |
| <a name="input_tags"></a> [tags](#input\_tags) | Tags applied to all resources, merged with (and taking precedence over) the default tags (`environment`, `managed-by`). | `map(string)` | `{}` | no |

## Outputs

| Name | Description |
| ---- | ----------- |
| <a name="output_container_app_name"></a> [container\_app\_name](#output\_container\_app\_name) | Name of the obsview container app, which `make deploy` passes to `az containerapp update`. |
| <a name="output_custom_domain_name"></a> [custom\_domain\_name](#output\_custom\_domain\_name) | The custom domain bound to obsview, if var.custom\_domain\_name is set. Empty otherwise. |
| <a name="output_custom_domain_verification_id"></a> [custom\_domain\_verification\_id](#output\_custom\_domain\_verification\_id) | Domain verification ID, published as the `asuid.<label>` TXT record before apply. |
| <a name="output_default_url"></a> [default\_url](#output\_default\_url) | The app's default `*.azurecontainerapps.io` URL, which the custom domain's CNAME points at and the smoke test checks. |
| <a name="output_identity_client_id"></a> [identity\_client\_id](#output\_identity\_client\_id) | Client ID of the app's managed identity, which `make deploy` sets as AZURE\_CLIENT\_ID. |
| <a name="output_identity_principal_id"></a> [identity\_principal\_id](#output\_identity\_principal\_id) | Principal ID of the app's managed identity, which the Microsoft app registration trusts (`make microsoft-sign-in`). |
| <a name="output_mcp_token"></a> [mcp\_token](#output\_mcp\_token) | The bearer token for obsview's /mcp. `make mcp-token` prints it. |
| <a name="output_microsoft_allowed_object_ids"></a> [microsoft\_allowed\_object\_ids](#output\_microsoft\_allowed\_object\_ids) | Who may sign in with Microsoft, which `make deploy` sets as MICROSOFT\_ALLOWED\_OBJECT\_IDS. Sensitive, to keep it out of the plan. |
| <a name="output_microsoft_client_id"></a> [microsoft\_client\_id](#output\_microsoft\_client\_id) | Client ID of the Microsoft app registration, which `make deploy` sets as MICROSOFT\_CLIENT\_ID. Empty while sign-in with Microsoft is off. |
| <a name="output_microsoft_tenant_id"></a> [microsoft\_tenant\_id](#output\_microsoft\_tenant\_id) | The tenant people sign in to, which `make deploy` sets as MICROSOFT\_TENANT\_ID. |
| <a name="output_passcode"></a> [passcode](#output\_passcode) | obsview's passcode. `make passcode` prints it. |
| <a name="output_resource_group_name"></a> [resource\_group\_name](#output\_resource\_group\_name) | This project's resource group. |
| <a name="output_session_key_secret"></a> [session\_key\_secret](#output\_session\_key\_secret) | Name of the container app secret `make deploy` maps to SESSION\_KEY. Missing until the secret exists. |
| <a name="output_url"></a> [url](#output\_url) | obsview's stable HTTPS URL: the custom domain when var.custom\_domain\_name is set. |
| <a name="output_workspace_id"></a> [workspace\_id](#output\_workspace\_id) | The shared Log Analytics workspace's customer ID, which `make deploy` sets as obsview's WORKSPACE\_ID. |
<!-- END_TF_DOCS -->

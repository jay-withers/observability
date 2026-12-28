variable "administrator_object_id" {
  description = "Entra object ID of the owner, who may always sign in with Microsoft. Not committed, though cd-terraform prints it in its logs: CI reads it from the TF_VAR_ADMINISTRATOR_OBJECT_ID variable github-repos sets on the `dev` environment; a local plan needs TF_VAR_administrator_object_id exported."
  type        = string
  sensitive   = true

  validation {
    condition     = can(regex("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$", var.administrator_object_id))
    error_message = "administrator_object_id must be a lower-case Entra object ID GUID."
  }
}

variable "environment" {
  description = "Deployment environment. Drives resource naming, and selects which shared platform environment obsview runs on."
  type        = string

  validation {
    condition     = contains(["dev", "stg", "prd"], var.environment)
    error_message = "environment must be one of: dev, stg, prd."
  }
}

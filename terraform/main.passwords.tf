# Not in a Key Vault: a Terraform-managed vault secret needs data-plane access just to plan.
# Rotating it also signs everyone out: the session cookie's key is derived from it.
resource "random_password" "passcode" {
  length  = 24
  special = false
}

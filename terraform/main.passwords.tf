# Not in a Key Vault: a Terraform-managed vault secret needs data-plane access just to plan.
# Rotating it also signs everyone out: the session cookie's key is derived from it.
resource "random_password" "passcode" {
  length  = 24
  special = false
}

# /mcp's bearer token, for Claude's custom connector. Long, as nothing rate-limits a guess.
resource "random_password" "mcp_token" {
  length  = 64
  special = false
}

# Helps sign Microsoft sessions, so the passcode alone can't forge one. Rotating it ends only those.
resource "random_password" "session_key" {
  length  = 64
  special = false
}

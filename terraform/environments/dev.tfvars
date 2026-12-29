environment = "dev"

# CNAME and asuid TXT records are in jay-withers/cloudflare's app_domains,
# DNS only (not proxied): the managed certificate is validated against the
# CNAME.
custom_domain_name = "observability.jaywithers.uk"

# The app registration `make microsoft-sign-in` made. Not a secret.
microsoft_client_id = "3fa50d38-2e45-4407-97b1-f9b32c63204b"

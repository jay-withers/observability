# observability

Dashboards over the shared Log Analytics workspace, for every app on the
[shared Container Apps environment](https://github.com/jay-withers/azure-container-apps):
did the last deploy work, is the app healthy, are its jobs running, what
is it costing, what is it vulnerable to, and what has shipped.

Five dashboards so far:

- **Deployments** (phase 1 of the observability plan), from the
  `Deployments_CL` table that
  [`container-apps-deploy.yml`](https://github.com/jay-withers/workflows)
  writes on every deploy.
- **Jobs and ops** (phase 2, liveness), from `OpsEvents_CL`: a heartbeat per
  Container Apps job, failed job runs, nightly Terraform drift per root and
  certificate expiry per custom domain.
- **Costs**, from `Costs_CL`: month to date and a month-end forecast against
  the monthly budget, daily spend by area, month to date by resource group and by
  service, and the nightly session-resource check. Figures are before any
  credit.
- **Security**, from `Vulnerabilities_CL` and security-testing's scan logs:
  every repository's open code scanning (Trivy, CodeQL) and Dependabot
  alerts, the checkov checks it skips, and each app's latest ZAP scan. See
  [Security](#security).
- **Delivery**, from `Delivery_CL` and `Deployments_CL`: the features and
  fixes each repository shipped, and how long failed deploys and serious
  vulnerabilities took to fix. See [Delivery](#delivery).

## obsview: the replacement for Grafana

`app/` is **obsview**, a small ASP.NET Core app (.NET 11, MVC with Razor
views) that replaced Grafana: the same tables, with charts designed for
them, built for a phone. It began as a FastAPI app and was ported to .NET in
November 2026 with its routes, queries and pages unchanged. It was built in
steps:

1. **Deployments**: KPI tiles with sparklines and deltas against the
   previous period, outcomes per day, a per-app deploy timeline, a 13-week
   activity calendar, lead-time distribution, per-app cards and the recent
   deploys.
2. **Jobs and ops** and **Costs**. Jobs and ops: a problems-now summary,
   counts per kind, a 30-day status grid per kind of check (worst status per
   day), certificate expiry as gauges, and failed job runs. Costs: month to
   date against forecast and the monthly budget as one bullet bar, daily spend
   stacked by area, a treemap of the month (area, resource group, service),
   the top resource groups and services, and the session resources.
3. **The cutover**: the container app runs obsview
   (`ghcr.io/jay-withers/observability/obsview`).
4. **Grafana retired**: its dashboards, image build and the never-used
   Grafana Cloud sync were removed.

(Grafana Cloud was never set up, so the views came before the cutover: it
could not leave Jobs and ops or Costs with nowhere to live.)

How it works:

- **One query per view.** It fetches the raw rows for the range (and the one
  before it, for the deltas) and computes every tile and chart in C#
  (`app/src/Obsview/Deployments.cs`), so the arithmetic is unit-tested
  rather than living in panel KQL. Results are cached in memory for five
  minutes, and the default view is fetched at start-up.
- **It reads the workspace as the container app's own identity**
  (`Log Analytics Reader`, already granted), by `WORKSPACE_ID`, the
  workspace's customer ID.
- **Charts are ECharts**, served from the image. The image fetches it at
  build time with a pinned SHA-256 (`app/Dockerfile`), because the file is
  over the repo's 500 KB limit and a CDN would need the CSP opened to it.
  Tiles and sparklines are plain HTML and SVG, drawn server-side.
- **A sign-in gate**: Microsoft, for the people you list, or a shared
  passcode (`APP_PASSCODE`). See [Signing in](#signing-in).
- **A read-only MCP server at `/mcp`** with its own bearer token, so Claude
  can answer questions about the estate (see
  [Asking Claude about the estate](#asking-claude-about-the-estate)).

Run it locally with `make run` (add `PORT=` if 8000 is taken). With no
`WORKSPACE_ID` it serves generated demo data under a banner. Put
`WORKSPACE_ID=<customer id>` in `.env` (from `.env.example`) after `az login` to read the real
tables as yourself. The passcode is `local` unless `APP_PASSCODE` says
otherwise; signing in with Microsoft needs the app's managed identity, so it
works only when deployed. `make test` builds the app with warnings as errors and runs its
tests along with the check scripts' tests; `make app-lint` checks its
formatting. The .NET SDK comes from `mise.toml` (`make install`).

## How it fits together

- **obsview** runs as a scale-to-zero container app on the shared
  environment, in this repo's own resource group (`rg-observability-dev`).
  The first page load after an idle spell waits on a cold start, which is
  accepted: it is opened a few times a week.
- **It keeps no state.** Every view is computed from the workspace on
  request, and cached in memory for five minutes.
- **What it reads** is the shared workspace, as its own managed identity
  (`Log Analytics Reader` on the workspace and nothing else).
- **The views are code in `app/`** (see "Changing a view" below).
- **Certificate expiry is checked here, nightly.** `schedule-expiry.yml` runs
  `scripts/check-expiry.sh` over `scripts/expiry-hosts.txt` (a TLS handshake
  per host, which doesn't wake a scale-to-zero app) and records one
  `OpsEvents_CL` row per host. A proxied host shows only Cloudflare's certificate, so
  `host at server` asks the server behind it. `make expiry` prints the same rows locally. Add
  a host to the file when a custom domain is bound.
- **Job heartbeats are computed here, daily.** `schedule-heartbeats.yml` runs
  `scripts/check-heartbeats.sh`, which learns each job's cadence from 30 days
  of `ContainerAppSystemLogs_CL` (no job list to maintain) and records one
  `heartbeat` row per job: `overdue` once its last success is older than 1.5x
  its longest normal gap, or `removed` once Resource Graph no longer lists
  the job, so a deliberately deleted one doesn't alert. security-testing's ZAP
  jobs are the exception, because each deploy's self-check completes them
  without scanning: the passive one is `overdue` after 7.5 days without a
  `run_complete` line that reports no errored target, and the active one, only
  run by hand, always reads `ok`. A log alert can look back only two days, too short
  for a weekly job, which is why this isn't an Azure Monitor rule. It also
  records a `check:` heartbeat for each daily check that writes `OpsEvents_CL`
  (each root's drift, cost-feed, vuln-feed, delivery-feed, expiry, session), `overdue` after 36 hours
  without a row, so a run that dies before it can post isn't silent. A drift
  root whose repo is renamed, archived, deleted, on Google Cloud (finances') or
  on AWS (repo-agent's) reads `removed` instead, except health's Azure standby: `gh repo list` gives the live
  repos, less those with the `gcp` or `aws` topic.
  `scripts/post-ops-events.sh` posts the rows for every scheduled check.
- **Session resources are checked here, nightly.** `schedule-session-resources.yml`
  runs `scripts/check-session-resources.sh`, one Resource Graph query for
  things billed by the hour that are meant to exist only for a working
  session: a firewall, a running AKS cluster, a VM that isn't deallocated, a
  non-Developer bastion, a VPN, application or NAT gateway, a Container Apps
  workload profile. It records one `session` row per category, `ok` or
  `running`, and obsview and the daily estate check flag `running`. To
  keep one overnight on purpose, tag it `session-until=YYYY-MM-DD`.
  `make sessions` prints the rows locally.
- **Costs are read here, daily.** `schedule-costs.yml` runs
  `scripts/check-costs.sh`, which asks Cost Management for the last seven days
  per resource and service (Azure revises a day for about three) and
  posts them to `Costs_CL`, with each row's resource group read from its
  resource ID (the query takes two groupings at most). The run also records a `cost-feed` row in
  `OpsEvents_CL`, so a broken feed shows as a failed check instead of leaving the
  dashboard stale. Both checks run as this repo's pipeline identity, whose subscription
  Reader is enough for Resource Graph and Cost Management. `make costs` prints
  the rows locally.
- **Security findings are read here, daily.** `schedule-vulnerabilities.yml`
  runs `scripts/check-vulnerabilities.sh` with a token from the
  `jay-withers-security-feed` GitHub App and posts every repository's open
  code scanning and Dependabot alerts, and its checkov skips, to
  `Vulnerabilities_CL` (in chunks under the ingestion API's 1 MB limit). It
  records a `vuln-feed` row in `OpsEvents_CL` like the cost feed, and
  `make vulns` prints the rows locally with your own `gh` token.
- **What shipped is read here, daily.** `schedule-delivery.yml` runs
  `scripts/check-delivery.sh` with the same GitHub App token and posts the
  last 90 days to `Delivery_CL`: every repository's features, fixes and
  Renovate updates, each with the release holding it, and the critical and
  high vulnerabilities it fixed. It records a `delivery-feed` row, and
  `make delivery` prints the rows locally.
- **Alerting is not here.** It stays in Azure Monitor (azure-container-apps),
  so nothing depends on the app being awake.

## Signing in

The passcode (`make passcode`) always works. **Sign in with Microsoft** appears
above it once it is set up, and lets in only the people you list. Either way the
session lasts 30 days.

To set it up, once, after the Terraform that adds the session key is live:

1. Run `make microsoft-sign-in`. It prints `az` commands and runs none of them.
   They create an app registration for this tenant only, let you in, consent for
   everyone it lets in, and trust the app's managed identity, so there is no
   client secret to keep or renew.
2. Run them in a shell signed in to Azure as yourself. The last one prints a
   `microsoft_client_id` line.
3. Add that line to `terraform/environments/dev.tfvars` and merge it.
4. Once cd-terraform has finished successfully, run cd-publish with the live
   release's tag (`make deployed-tag`). A Terraform change alone doesn't reach
   the app, and a cd-publish started by hand doesn't wait for one.
5. Open <https://observability.jaywithers.uk/login>, choose **Sign in with
   Microsoft**, and check you land on the home page.

You are always on the list, from the `TF_VAR_ADMINISTRATOR_OBJECT_ID` secret
github-repos sets.

**To add someone else**, whether or not they have a Microsoft account:

1. In the [Entra admin center](https://entra.microsoft.com), choose **Users →
   New user → Invite external user** and enter their email address. They accept
   the emailed invitation; without a Microsoft account, they sign in with a code
   Microsoft emails them.
2. Under **Enterprise applications → obsview → Users and groups**, add them.
3. Copy the **Object ID** from their user page, and add it to your list of
   everyone but you, as JSON on one line: `["<object id>", "<object id>"]`.
   Keep the full list in your password manager: GitHub can't show it again, and
   each change replaces the whole of it. Never commit it.
4. Run this and paste the list when it asks:

   ```bash
   gh secret set TF_VAR_MICROSOFT_GUEST_OBJECT_IDS --env dev --repo jay-withers/observability
   ```

   Always a secret, never a variable: variables show in the public Actions logs.
5. Start a new cd-terraform run. Only once it has finished successfully, run
   cd-publish with the live release's tag: started sooner, it deploys the old
   list.

**To remove someone**, take their ID out of the saved list and repeat steps 4
and 5. When nobody is left, delete the secret in step 4 instead of setting `[]`,
which GitHub would then mask wherever it appears in the logs:

```bash
gh secret delete TF_VAR_MICROSOFT_GUEST_OBJECT_IDS --env dev --repo jay-withers/observability
```

Their session ends when cd-publish has finished, not before, so check that it
succeeded. Then remove them from **Users and groups**.

**To change the passcode**, as you should if someone you removed knows it, export
the [two variables a local apply needs](#the-custom-domain) first, or it empties
the guest list. This signs everyone out: `make init`, then
`terraform -chdir=terraform apply -var-file=environments/dev.tfvars -replace=random_password.passcode`,
and restart obsview's active revision.

**To turn it off**, delete the `microsoft_client_id` line and merge. Once
cd-terraform has finished successfully, run cd-publish with the live release's
tag. The button goes, and everyone who used it is signed
out. Then delete the app registration.

If the button is missing, look in `make logs` for "Microsoft sign-in is off",
which names the setting at fault. If signing in fails, the line there says why, with
Microsoft's `AADSTS` error code if it gave one.

## First-time setup

In order, once:

1. **github-repos** already lists this repo as a state consumer, so the OIDC
   identity and the `dev` environment's `AZURE_*` variables exist.
2. **Merge the first pull request.** `cd-tag` releases and publishes
   `ghcr.io/jay-withers/observability/obsview`. Its deploy job fails, because
   the app does not exist yet: expected, and the `deploy-failed` issue closes
   on the next successful deploy. Terraform never names a release: it creates
   the app on dev-containers' `placeholder` image, which answers 200 on every
   path, and the first deploy puts obsview on.
3. **Make the package public**: GitHub → your packages →
   `observability/obsview` → Package settings → Change visibility. New
   packages start private whatever the repository's visibility, and the
   container app has no pull secret.
4. **`make apply` locally** (as yourself, `az login` first, with
   `TF_VAR_administrator_object_id` exported: your Entra object ID). It creates the
   workspace role assignment, which is outside this project's resource group
   and so beyond the pipeline identity. The group itself comes from
   github-repos (`create_resource_groups`, step 5), which must be applied
   first.
5. **github-repos**: add `deploy_resource_groups = ["rg-observability-dev"]`,
   `create_resource_groups = true`, the `cae-platform-dev` join and
   `send_events = true` to this repo's `state_consumers` entry, and
   `make apply` there. (It was done in this order the first time, with a
   local apply creating the group; on a rebuild, do this before step 4.) From then on cd-terraform
   applies, cd-publish deploys, and every deploy is recorded like any app's.
   Re-run the failed deploy from step 2 (or `make deploy IMAGE_TAG=<release>`)
   to replace the placeholder with obsview.
6. **`make url`**, and sign in with `make passcode`. [Signing in](#signing-in)
   sets up Microsoft.
7. **The security feed's GitHub App**, for `schedule-vulnerabilities` and
   `schedule-delivery`:
   - Create a GitHub App named `jay-withers-security-feed` (Settings →
     Developer settings → GitHub Apps → New), with no webhook and these
     repository permissions, all **read-only**: Metadata, Contents, Code
     scanning alerts and Dependabot alerts. Nothing else.
   - Install it on **all repositories** of `jay-withers`, so a new repo is
     read without another step.
   - Generate a private key, then in this repo's **`dev` environment** add
     the variable `SECURITY_FEED_APP_ID` (the app's ID) and the secret
     `SECURITY_FEED_APP_KEY` (the whole `.pem`).
   - Run `schedule-vulnerabilities` from the Actions tab once; `/security`
     fills from its rows. Then `schedule-delivery`, for `/delivery`. The
     `Vulnerabilities_CL` and `Delivery_CL` tables come from
     azure-container-apps, which must be applied first.

## The custom domain

obsview is served at `observability.jaywithers.uk` (`custom_domain_name` in
`environments/dev.tfvars`) with a free Azure-managed certificate, the same
way career is. Its CNAME and `asuid` TXT records are
the `observability` entry in [jay-withers/cloudflare](https://github.com/jay-withers/cloudflare)'s `app_domains`, **DNS
only**, never proxied, or certificate validation fails (`make dns` prints
what they should be). Both must resolve before the apply.

Adding or changing the domain is a **local** `make apply`, then
`make bind-domain`: the certificate is created in the platform's resource
group, which cd-terraform's identity cannot write to, and the provider cannot
finish the bind itself (hashicorp/terraform-provider-azurerm#27362). Every
local plan or apply needs `TF_VAR_administrator_object_id` exported, and
`TF_VAR_microsoft_guest_object_ids` too if there are guests, or it empties the
list. `gh variable list --env dev` shows the first; the second is the list you
saved in [Signing in](#signing-in).
obsview's links are relative, apart from the Microsoft button's, which uses
`PUBLIC_URL`: `make deploy` sets it from Terraform. A new domain also needs its
`/login/microsoft/callback` added to the app registration's redirect URIs.
The default `*.azurecontainerapps.io` URL keeps working, and the smoke test
uses it.

## Asking Claude about the estate

`/mcp` is a read-only [MCP](https://modelcontextprotocol.io) server, so a
Claude app can answer "did anything fail overnight?" or "what are we spending
on career?" from the same queries and code as the pages. It is off (404) until
the app has a token.

| Tool | Returns |
|---|---|
| `estate_summary` | The home page's figures: deploys, problems and error lines for the apps and the platform, the month's spend against the budget, SLO statuses, security and delivery |
| `list_apps` | Every app with its domains, deploys, success rate, last deploy, problems, spend and error lines |
| `app_summary` | One app's page: deploy figures, recent deploys, checks, failed runs, costs and commonest errors |
| `deployments` | Deploys in the range, by app and outcome, with the range's figures against the one before |
| `checks` | Each check's state now, problems first, failed runs, certificates, and checks gone quiet |
| `check_history` | The rows the checks wrote, newest first (30 days at most) |
| `errors` | Console-log errors grouped as the pages group them, with each workload's true count |
| `costs` | Spend over the range by service and resource, day by day; the whole estate's adds the month, forecast, budget and areas |
| `slos` | Each app's SLIs over the rolling 28 days, budget left and burn rates |
| `security_findings` | The vulnerability feed's latest complete run: findings to act on, waiting upstream, waivers, per-repo counts and ZAP scans |
| `shipped` | Features and fixes over 12 weeks and when each went live |
| `time_to_fix` | Failed deploys and vulnerabilities, fixed and open, and how long they took |

Every tool reads; none changes anything. `days` takes the pages' ranges (1, 3,
5, 7, 30, 60 or 90). Lists come a page at a time, and a cut answer says how to
get the rest. A query that fails leaves its figures null and is named under
`unavailable`, or fails the tool when the answer is nothing without it. Links
are sent only when they are GitHub's. Never sent: the passcode, this token or
anything else from the app's settings. Error lines and failed-run samples are
sent as their first line only, with addresses, user agents, `Authorization`
and cookie values, and query strings masked, as anyone can get text into a
log; the pages show them whole but for query strings and a sign-in's code, state
and secrets. What else a tool returns goes to Claude,
finding summaries included.

To set it up:

1. Apply the Terraform that adds the token first: start a new cd-terraform
   run from the Actions tab. Then run cd-publish with the release's tag;
   `make deploy` maps the secret to `MCP_TOKEN`. The `mcp-token` secret must
   exist before a deploy references it, so a deploy before the apply stops
   with "apply first", and the deploy-failed issue or "may be down" alarm it
   raises is harmless: the app was never touched. Apply, then run cd-publish
   again.
2. `make mcp-token` prints the token. Keep it in your password manager.
3. In claude.ai, add a custom connector with the URL
   `https://observability.jaywithers.uk/mcp` and the token as its API key,
   which it sends as `Authorization: Bearer <token>`.

The token opens `/mcp` only, never the pages, and neither the passcode nor
Microsoft sign-in opens `/mcp`. Without the right token it answers 401, and to anything but POST
405: no stream is kept open, so the app still scales to zero.

To change the token, export the
[two variables a local apply needs](#the-custom-domain) first, or it empties the
Microsoft guest list. Then `make init`, and
`terraform -chdir=terraform apply -var-file=environments/dev.tfvars -replace=random_password.mcp_token` (a local
apply, like the custom domain's), restart obsview's active revision (a secret
change makes no new revision, and a running replica keeps the old value), then
add the connector again with the new token. To turn `/mcp` off, take
`MCP_TOKEN=secretref:mcp-token` out of `make deploy` and deploy: with no token
it answers 404.

## Commands

```bash
make install          # mise tools and pre-commit hooks
make lint             # every hook against every file
make test             # the app's build and tests and the check scripts' tests (Azure stubbed out)
make typecheck        # the app's build with warnings as errors, as CI builds it
make app-lint         # dotnet format --verify-no-changes over the app
make run              # serve obsview locally (demo data unless .env sets WORKSPACE_ID)
make validate         # terraform init (no backend) + validate
make init             # terraform init against dev's backend
make fmt              # terraform fmt -recursive
make plan             # terraform plan for dev
make apply            # the first apply, and custom-domain changes; cd-terraform otherwise
make outputs          # this deployment's outputs
make build            # build the obsview image for linux/amd64
make push             # push it to ghcr.io (needs write:packages)
make deploy IMAGE_TAG=vX.Y.Z
make logs             # tail obsview's logs
make secrets          # says there's nothing to set: Terraform generates every secret
make deployed-tag     # the image tag live on obsview
make smoke IMAGE_TAG=vX.Y.Z
make url              # obsview's URL
make dns              # the DNS records the custom domain needs
make bind-domain      # finish binding the managed certificate after an apply
make passcode         # obsview's passcode
make mcp-token        # the bearer token for /mcp (Claude's custom connector)
make microsoft-sign-in # the az commands that set up Microsoft sign-in, to run once
make expiry           # the TLS expiry rows schedule-expiry would record
make sessions         # the session-resource rows schedule-session-resources would record
make costs            # the Costs_CL rows schedule-costs would record
make vulns            # the Vulnerabilities_CL rows schedule-vulnerabilities would record
make delivery         # the Delivery_CL rows schedule-delivery would record
```

## CI/CD

Every workflow calls a shared one in
[jay-withers/workflows](https://github.com/jay-withers/workflows), pinned by
SHA, apart from the scheduled checks, which run this repo's scripts.

- **ci-pre-commit**, **ci-dotnet** (obsview's build, format check, tests
  and coverage), **ci-container-build** (build plus Trivy, and the image's
  .NET runtime against `mise.toml`) and **ci-terraform** (validate, then a
  real plan of dev on the PR) on pull requests. **ci-codeql** scans the C#
  and the workflows.
- **cd-tag** → **cd-publish**: a release on every merge, publishing
  `ghcr.io/jay-withers/observability/obsview` and deploying it with the
  shared smoke test and rollback, like any app. A release with a major
  dependency update, or while Terraform is waiting or failed, opens a
  `deploy-pending` issue instead.
- **cd-terraform**: applies dev on merge, before the release deploys. A plan
  that deletes or replaces anything applies nothing: it opens a
  `terraform-pending` issue, and **Actions → cd-terraform → Run workflow**
  applies it.
- **schedule-expiry**, **schedule-heartbeats**, **schedule-session-resources**,
  **schedule-costs**, **schedule-vulnerabilities** and **schedule-delivery**: the nightly and daily checks described in
  [How it fits together](#how-it-fits-together). Each can also be run by hand.
- **schedule-drift**: a nightly plan of dev, recorded in `OpsEvents_CL`.
- **manual-terraform-unlock**: releases a stuck state lock.

## Changing a view

A view is one KQL query for raw rows (`Kql` and `Window` in its class under
`app/src/Obsview/`) and a pure function that turns them into tiles and chart
data (`Build`), with its tests in `app/tests/Obsview.Tests/`. The page is a
Razor view under `app/src/Obsview/Views/`; the charts are drawn by
`wwwroot/static/app.js` from the JSON the view embeds. `make run` serves
it on demo data.

The home page, `/`, is a tile for each of the pages, **Apps**, **SLOs**,
**Platform**, **Overall**, **Security** and **Delivery**, with its headline: the apps'
deploys, problems and errors, how many apps are within their error budgets,
the platform's problems now and errors, the month's spend against the
budget, the critical and high findings there is something to do about, and
the features and fixes shipped.
`/apps` has a tile per app and,
under them, every app's deploys together (deploys are all apps': only
container-apps-deploy records them). Each app has its own page,
`/apps/<repo>`, with that app's deploys, checks, failed runs and crashes,
spend and logged errors over the selected range. `/platform` is everything no
app owns: landing zone, shared environment, Cloudflare and AKS drift, session
resources, the cost feed and the shared resource groups' spend. An app's and
the platform's costs are only their own rows, stacked by their own services.
`/overall` is the whole subscription's costs: the month against the budget,
daily spend stacked by area, the treemap (area, resource group, resource,
service) and the range's spend by area, resource group, service and
resource. Every page opens on the last 7 days, and its section links stay
pinned while it scrolls. Which rows belong to
an app is set in `app/src/Obsview/Apps.cs`: add a row there when a new app
joins the estate, or its rows show up under Platform. The old
`/deployments`, `/ops` and `/costs` URLs redirect (`/costs` to Overall).

## SLOs

`/slo` is a tile per app with its service level objectives over a rolling
28 days: its worst status, the error budget it has least of, and each SLI
against its target. Open one for `/slo/<app>`: each SLI's value, budget left,
bad events against those allowed, burn rate over the last day and week, and
the budget's burn-down by day.

| SLI | Good events | Target | Source |
| --- | --- | --- | --- |
| Availability | Requests answered without a 5xx | 99.5% | `ContainerAppHTTPLogs` |
| Latency | Requests answered within 1,000 ms | 95% | `ContainerAppHTTPLogs` |
| Job runs | Job executions that completed | 95% | `ContainerAppSystemLogs_CL` |
| Deploys | Deploys that succeeded | 90% | `Deployments_CL` |

Availability and latency apply to apps with ingress; security-testing runs
jobs only. An app is *within budget* with a quarter or
more of every budget left, *at risk* under a quarter, and *budget spent* at
none. The targets are `Slo.Objectives` in `app/src/Obsview/Slo.cs`. Alerting
stays in Azure Monitor: these pages only show the figures.

## Security

`/security` is a tile per repository from the vulnerability feed's latest
run, worst first. Each tile leads with what can be acted on: the open
findings to act on, how many of those are critical or high, and a badge for
the worst of them. Beneath, as background, are the findings *waiting
upstream*, Trivy CVEs with no fixed version published upstream (with
their critical and high split), then its checkov waivers and the count per
tool. A repository whose only findings are waiting upstream reads "Nothing to
act on" under a neutral "waiting upstream" badge. Every other open finding is
actionable: a Trivy CVE with a fix, a Trivy secret or misconfiguration
(no CVE), and every CodeQL and Dependabot alert.
Repositories sort by their worst actionable finding, then by what is waiting;
the line above the tiles gives the critical and high to act on and how many
more are waiting. Under them is a tile per app with
security-testing's latest weekly passive ZAP scan: its alerts per risk level
and when it ran. Open a repository for `/security/<repo>`: its findings to
act on, then those waiting upstream, each with its severity, tool, CVE or
rule, package, whether a fix exists, where, and a link to the alert on
GitHub, and its accepted waivers apart (the check, the reason its comment
gives, flagged when there is none, and a link to the line).

| Source | What | Table |
| --- | --- | --- |
| Code scanning | Trivy's image CVEs, CodeQL's alerts (quality alerts low or note), any other tool's | `Vulnerabilities_CL` |
| Dependabot | Vulnerable dependencies | `Vulnerabilities_CL` |
| checkov | The checks each repo skips (inline, `.checkov.yaml`, its checkov script, pre-commit) | `Vulnerabilities_CL` |
| ZAP | security-testing's ZAP jobs' `scan_finished` log lines | `ContainerAppConsoleLogs_CL` |

checkov shows only skips: the pre-commit gate blocks any other failing check
from merging, so a skip is the only way a finding reaches main. Waivers are
accepted, so they never raise a repository's severity. A CodeQL quality alert
(one with no security severity) reads low or note, so only CVEs and security
queries count as medium and above. A repository with code scanning and
Dependabot both off reads "not scanned", never clean.

The view reads only the latest complete feed run, estate-wide, so a fixed
alert or an archived repo drops out on the next run. A run that died part-way
through posting is passed over, and the page says it didn't finish; past 36
hours the page says the feed is stale, and its `vuln-feed` check on Platform
says why. The ZAP tiles read only security-testing's own ZAP jobs' log lines. The setup is step 7 of
[First-time setup](#first-time-setup).

## Delivery

`/delivery` is two tiles, each opening its own page. Both cover fixed
windows, so there is no range to pick.

- **Shipped** (`/delivery/shipped`): features and fixes per week for 12 weeks,
  then each repository's, with a link to each PR. Renovate's updates are only
  counted. An app's change ships with the first successful deploy at or above
  its release, and reads *not live yet* until then. A change that touches
  nothing in the app's image (a CI, docs or Terraform fix) may never be
  deployed, so it ships on release, as every other repository's changes do.
- **Time to fix** (`/delivery/fixes`): the typical and longest times over 90
  days, and what is still open. A failed deploy runs from the first failed or
  rolled-back one to the app's next good one; a vulnerability from its alert
  opening to its fix, critical and high only.

Bug fixes aren't timed, as nothing records when a bug was found.
Vulnerability times include waiting for an upstream fix, and past bulk
clean-ups skew the early figures. Failed builds and Terraform runs aren't
included.

## Costs

The container app scales to zero, so it bills only while someone has it open.
It keeps no database, so it has no cost of its own. The scheduled checks run on GitHub-hosted runners and
add a few hundred rows a night to the workspace, inside its free grant.

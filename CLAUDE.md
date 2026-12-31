# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this repo does

Dashboards for the jay-withers Container Apps estate: a scale-to-zero
container app on the shared environment, reading the shared Log Analytics
workspace. It shows deployments (`Deployments_CL`), jobs and ops
(`OpsEvents_CL`), costs (`Costs_CL`), app errors (console logs), security
findings (`Vulnerabilities_CL`, plus ZAP's scan logs) and what shipped
(`Delivery_CL`), as a page per app, a Platform page for the shared
infrastructure, a Security page and a Delivery page, and the same views as
read-only MCP tools at `/mcp` for Claude. It also runs
the checks that feed them: `schedule-expiry`, `schedule-heartbeats`,
`schedule-session-resources`, `schedule-costs`, `schedule-vulnerabilities`
and `schedule-delivery`. `README.md` covers the
why and the first-time setup; this file covers the traps.

**The container app runs obsview** (`app/`, README "obsview"), an ASP.NET
Core app (.NET 11, MVC with Razor views) that replaced Grafana. It was a
FastAPI app until the port to .NET (2026-11-27), which kept its routes,
queries, cookies and page markup. Grafana, its image and the
Grafana Cloud sync were removed after the cutover; a new view goes in obsview.

A tenant of [azure-container-apps](https://github.com/jay-withers/azure-container-apps),
shaped like health: its own resource group and identity, the environment
and workspace resolved by name, never by remote state.

## Decisions not to re-litigate

- **obsview is .NET, not Python** (ported 2026-11-27). The estate's first
  .NET app, chosen because it was the best fit: it uses nothing from appkit,
  has no data of its own, and its one SDK (Azure Monitor Query) is
  first-party in .NET. Every route, query, cookie, header and page carried
  over, and all 186 Python tests were ported to xunit. Rolling back is a
  redeploy of v0.24.7, the last Python release: there is no data to
  migrate.
- **MVC with Razor views**, not Blazor or Razor Pages: the pages are
  server-rendered HTML over one query each, as the Jinja templates were,
  and `app.js` draws the charts. Tests run on Microsoft.Testing.Platform
  (`app/global.json`), as workflows' `dotnet.yml` requires.
- **The demo's numbers changed with the port**: it is seeded `System.Random`,
  not Python's, so the same shapes (the late scanner, career's bad evening,
  market-agent's slow api) with different figures. Nothing reads them but
  screenshots and the route tests, which assert shapes, not figures.
- **The passcode is a container app secret from `random_password`**
  (`make passcode`), never a Key Vault secret: a Terraform-managed vault
  secret needs data-plane access just to plan, which the pipeline identity
  lacks (the estate's documented trap). No Key Vault exists here at all.
- **Sign in with Microsoft, beside the shared passcode** (`Web/MicrosoftSignIn.cs`).
  The user overturned "no Entra SSO" on 2026-12-28: Azure apps use Microsoft,
  Google Cloud ones Google. The passcode stays as the fallback, so a missing or
  bad Microsoft setting only hides the button.
- **It is a port of appkit's Google flow, not ASP.NET's OpenIdConnect
  handler**: that brings its own cookie scheme, several packages, a metadata
  fetch and Data Protection keys that die with the replica mid-sign-in. This
  gives out `Session`'s own cookie.
- **People are allowed by object ID, never email, `preferred_username` or
  `upn`**, which Microsoft documents as unsafe to authorise by.
- **No client secret**: the app registration trusts the managed identity, whose
  token is the client assertion.
- **obsview, not Grafana.** The self-hosted Grafana's views were stat
  tiles and tables, slow to open and poor on a phone; obsview replaced it
  (2026-11-17). A move to Grafana Cloud was planned and never set up, so
  there is no stack or app registration to clean up. The old
  `observability/grafana` GHCR package is no longer built or deployed.
- **Created on dev-containers' `placeholder:latest`, never a release tag.**
  Terraform needs an image before any release exists; a guessed tag (v0.0.1
  vs v0.1.0, observability#4) passes plan and apply and fails only on the
  pull. The placeholder answers 200 on every path on `$PORT`, which is why
  `PORT` is set. The first deploy puts obsview on.
- **Scale to zero**, cold start accepted (decided at the obsview cutover,
  2026-11-17). It is opened a few times a week, and the daily estate check
  reads it over MCP each morning, which wakes it: nothing needs it to stay awake.
- **The app repos' shared smoke test** (jay-withers/workflows'
  `scripts/smoke.sh`, which `make smoke` fetches at the commit cd-publish
  pins; no copy here): `/healthz` must report the tag, then `/readyz`, which queries
  the workspace as the app's identity, must answer 200. With
  `browser-check: true` in cd-publish it then loads `/` (the login page,
  unauthenticated) in Chromium, and any console error rolls the release back.
  Grafana had a smoke test of its own until the cutover.
- **GitHub's security data reaches obsview only as workspace rows**: a
  scheduled workflow (`schedule-vulnerabilities`) reads it with a read-only
  GitHub App token and posts `Vulnerabilities_CL`. The app never holds a
  GitHub token, so it keeps one identity (`Log Analytics Reader`) and no
  secret beyond its passcode, its `/mcp` token and its session key.
- **Anyone who can post to the events rule can forge feed rows.** Every
  identity with `send_events` posts through the same data collection rule,
  so it could write `Vulnerabilities_CL` rows that look like the feed's, as
  it already could `Deployments_CL`, `OpsEvents_CL` and `Costs_CL`.
  obsview reads only rows whose `RunUrl` is one of this repo's workflow
  runs (`Vulnerabilities.RunPrefix`), which stops mistakes, not a
  determined forger. Splitting the rule so only this repo can write the
  table is the user's call (azure-container-apps), not made here.
- **`/mcp` is read-only**: every tool reads the workspace through the pages'
  own queries and builders (`Web/EstateTools.cs` over `Web/Estate.cs`) and is
  marked read-only, and none sends the passcode, the token or any setting.
  A tool that changes something is a new design (and a second identity), not
  another tool.
- **`/mcp` is POST only and stateless** (`McpGate` in `Web/Mcp.cs`, and
  `Stateless` set in `Program.cs` rather than left to the SDK's default): a
  session needs replica affinity, and a GET event stream would keep a replica
  up, so the app could never scale to zero.
- **`/mcp` skips the CSRF check**: it takes a bearer token and never a
  cookie, so a cross-site post can't ride on a signed-in browser, and a
  server's post may carry any `Origin`. The pages keep the check.
- **The `/mcp` token is a container app secret from `random_password`**
  (`make mcp-token`), as the passcode is, and for the same reason.
- **checkov shows skips only**, as accepted waivers: the pre-commit gate
  blocks any other failing check from merging, so there is nothing else on
  main to show. Running checkov in the feed would add minutes per repo for
  findings that can't exist.

## Traps

- **The resource group is github-repos'.** It creates `rg-observability-dev`
  (`create_resource_groups`) and grants the pipeline identity Contributor and
  conditioned RBAC Administrator on it, so role assignments *inside* the group
  apply in CD. This config reads it by data source; a `removed` block dropped
  the original from state. The `Log Analytics Reader` assignment on the
  platform's workspace is outside the group, so changing it is still a local
  apply.
- **New GHCR packages start private.** A new image name must be flipped to
  public once after its first push (as `observability/obsview` was); the
  app has no pull secret.
- **The custom domain is a local apply plus `make bind-domain`.** The managed
  certificate is a child of the shared environment in `rg-platform-dev`,
  where cd-terraform's identity cannot write, and the provider cannot finish
  the bind (#27362). `certificate_binding_type` is under `ignore_changes`, or
  every plan would propose unbinding it. The DNS records are in
  jay-withers/cloudflare's `app_domains`, and must stay DNS only.
- **`make deploy` owns the image and the whole env**, and both are under
  `ignore_changes`. Like health, it sets `IMAGE_TAG` on each deploy, because
  Terraform can't own a value that changes per release without showing
  drift on every plan. **Unlike health it uses `--replace-env-vars`**, not
  `--set-env-vars`: every variable the app reads is listed there, and
  anything not listed (a portal edit, Terraform's create-time `PORT`) is
  dropped on the next deploy. A new setting goes in the Makefile's `deploy`
  (values from Terraform outputs), and lands on the next deploy, not the
  next apply. It reads every output before touching the app, so a missing
  one stops the deploy instead of writing an empty value; only
  `microsoft_client_id` may be empty.
- **Object IDs are never committed: this repo is public.** The owner's comes from
  the `dev` environment's `TF_VAR_ADMINISTRATOR_OBJECT_ID` secret, the guests'
  from its `TF_VAR_MICROSOFT_GUEST_OBJECT_IDS` secret, which
  `terraform-deploy.yml` reads only from callers with `secrets: inherit`. Never
  make that one a variable: they show in public Actions logs. Their output is
  sensitive, and `make deploy` silences az, which would print the env. A local
  apply without the guests' list exported empties it.
- **A cd-publish started by hand doesn't wait for cd-terraform.** Run too soon
  after a change to who may sign in, it deploys the old list, and someone removed
  stays signed in.
- **A container app secret can't be removed while a revision's env
  references it.** Drop the env reference in `make deploy` and deploy it
  before the Terraform change that removes the secret (as Grafana's
  `admin-password` went).
- **The scheduled checks run as the pipeline identity, not the app's.**
  Its subscription Reader is what reads Resource Graph and Cost Management.
  The app's own identity has `Log Analytics Reader` on the workspace and
  nothing else, and needs nothing more: costs reach it as `Costs_CL` rows.
- **Every `session` category gets a row on every run**, `ok` when nothing is
  up. Checks take the latest row per Kind and Name, so dropping the `ok`
  rows would leave a deleted firewall's check failing. A new category goes in the
  script's list *and* its KQL `case`.
- **Cost areas are fixed groups of resource groups**, so each keeps its
  colour whatever the month's ranking. A new resource group falls into
  "landing zone and other" until it is added to `Costs.Areas` in
  `app/src/Obsview/Costs.cs`.
- **The check scripts are tested in pre-commit, not a workflow.**
  `tests/run.sh` (`make test`) runs each `tests/*.test.sh` against stub `az`,
  `curl`, `openssl`, `sleep`, `gh`, `git` and `terraform` (for `make deploy`) written onto PATH, and the `script-tests` hook
  runs it, so `pre-commit / Pre-commit` fails a PR that breaks a check. A
  change to a check's jq or its retry, status or session rules needs a test
  there. The KQL itself is not exercised; check it against the workspace.
- **The vulnerability feed posts the whole estate under one `RunUrl`**
  (with `/attempts/<n>`, so a re-run is its own run), ending with a
  `run-complete` row (Repo empty). `post-ops-events.sh` posts chunks under
  the ingestion API's 1 MB limit in order and stops at the first refused,
  so that row lands only if every row before it did. (Ingestion can make
  the rows of a run visible out of order for a minute or two, so the closing
  row may briefly show before an earlier chunk's rows: accepted, since the
  next page load after the cache expires reads them all.) Readers take the
  newest run with it, estate-wide, not per repo, so an archived repo or a
  fixed alert drops out on the next run and a half-posted run never passes
  for current. A repo with nothing gets a `none` row, so clean reads apart
  from unread; one with code scanning and Dependabot both off gets
  `unscanned`, never clean. Only GitHub's own "disabled" answers (code
  scanning's "no analysis found", "Advanced Security must be enabled",
  "Code scanning is not enabled"; Dependabot's "alerts are disabled" or
  "not enabled") skip a source; any other 403 or 404 (a permission the App
  lacks, a rate limit) fails the run, which writes `vuln-feed failed`, and
  the `vuln-feed ok` row is written only after every chunk is in. A CodeQL
  quality alert (no security severity) reads error low, warning and note
  note: only security queries and CVEs reach medium and above. The token
  reaches git through `GIT_CONFIG_*` in its environment, never its
  arguments or the clone's `.git/config`, and no symlink is followed out of
  the clone. Log Analytics reserves `Title` as a column name, so the
  finding's text is `Summary`. API data reaches jq by file (`--slurpfile`)
  or stdin, never `--arg`/`--argjson`: one repo's alerts can pass Linux's
  128 KB limit on a single argument, and the first real run died of it.
- **The delivery feed (`check-delivery.sh`) follows the same rules**, and
  shares the repo list, alert reading and git sign-in with the vulnerability
  feed (`scripts/github-feed.sh`). **An app's released commit that changes
  nothing in its image is sent with a `ReleasedAt` and no `Version`**, because
  cd-tag may never publish it: the paths come from the `git diff --quiet ...
  -- <paths>; then` line in that repo's `cd-tag.yml`. Reword that line in an
  app and its CI and docs fixes read "not live yet" until the next deploy.
- **`pre-commit run --all-files` skips untracked files.** `git add` new files
  before `make lint`, or terraform-docs, tflint and checkov never see them.

## obsview (`app/`)

- **A view is one query for raw rows plus a pure function over them**
  (`Deployments.Kql`/`Window`/`Build`). Put the arithmetic in C# with a
  test, not in KQL. The window goes in as the query's `timespan`, never
  interpolated; the only interpolated value is `ENVIRONMENT`, which
  `Settings` holds to a slug.
- **ECharts is fetched by the Dockerfile with `--checksum`**, never
  committed (it is over the 500 KB hook) and never loaded from a CDN (the
  CSP is `script-src 'self'`). Its URL and hash live only on the Dockerfile's
  `ADD` line; `make app-vendor` reads them from there. Renovate does not see
  it.
- **Chart colours come from CSS tokens** in `static/app.css`, which
  `static/app.js` reads at draw time; light and dark are each their own
  steps. Outcomes use the status colours, triggers a fixed colour per name
  (never by rank). No inline `<script>` that executes: the chart payload is
  a `type="application/json"` block (serialised snake_case, the names
  `app.js` reads, by `Queries.Json`), and `SecurityHeaders` in
  `Web/Security.cs` (the set health sends) sets the CSP. `app.js` and
  `app.css` were carried over unchanged from the Python app; the views emit
  the same `data-chart`/`data-group` hooks they read.
- **No `WORKSPACE_ID` means demo data** (`Demo.cs`), under a banner, so
  `make run` and the route tests need no Azure. A new table a view reads
  needs demo rows there too.
- **Jobs and ops reads "now" as each check's latest row in 48 hours**, and
  counts as problems exactly the statuses Grafana did (`Ops.Problems`). A
  status a check invents later reads as neutral (`Ops.Severity`), not ok.
  Its status grid is capped at 30 days whatever the range.
- **The Costs forecast divides by days with data, not days elapsed**, as
  Grafana's did: the feed lags a day or two. The daily chart ends at the
  last day with data for the same reason. The budget is `BUDGET`
  (default 10, in the billing currency), kept equal to azure-landingzone's
  `monthly_budget`, which sends the alerts.
- **A day's costs are its latest run's rows, summed** (`Costs.Kql`), not
  `arg_max` per key: each run re-posts seven days, a key that fell to zero
  has no new row to replace its old one, and the rows from before
  `ResourceId` was sent (per group and service) would double the newer
  per-resource ones. `ResourceId` is azure-container-apps' column, read with
  `column_ifexists`; the feed groups by it and service (Cost Management
  takes two groupings at most) and reads the resource group from the ID.
- **Costs follow the range; the budget card stays the month.** The total,
  the breakdowns and the treemap cover the selected range, ending on the
  last day with data. The "vs prior" delta is shown only when the data
  reaches back to the start of the prior range, so retention can't pass for
  a rise from nothing. The ranges are `Queries.Ranges` (1 to 90 days), 7 by
  default; the
  event tables keep 90 days (azure-container-apps), so the delta never shows
  on 60d or 90d, and console logs keep the workspace's 30, so errors reach
  back 30 days at most.
- **The pages are Apps, SLOs, Platform, Overall, Security and Delivery**, the estate's rows sliced by
  `Apps.All`, plus the whole subscription's costs. `/` is a tile per page
  with its headline figures (`PagesController.Home`): it reads the apps
  index's queries (`Queries.IndexQueries`, so the warm-up covers both),
  every one optional, and counts the platform's problems as `/platform`
  does, quiet always-reporting checks included (`PagesController.Silent`).
  Its figures are built by `Estate.Home`, which `estate_summary` shares.
  `/apps` has a tile per app and every app's deploys together;
  `/apps/<slug>` is one app; `/platform` is the complement, whatever no app
  owns (`Apps.Platform*`). All use the same builders over filtered rows, the
  same queries and windows (`Queries.AppQueries`, so they share the cache),
  and the same partials (`Views/Shared/_Deployments.cshtml`, `_Ops`,
  `_Costs`, `_Errors`, with `PerApp` hiding the ops count tiles and the "By
  app" links, and `data-group` keying each chart's data). An app's or the
  platform's costs are its own rows only, built with `byArea: false`: the daily chart
  stacks its top services and the treemap starts at its resource groups, so
  nothing names another area. The budget card, the area stacking and the
  by-area bars are the whole subscription's, on `/overall` alone
  (`PagesController.Overall`, `Overall` in `_Costs.cshtml`), which reads the
  same costs query and range end as the other pages. A new app is a row in
  `Apps.All`; its `Prefix` is the repo's `project_name`, which names its
  resource group and Container Apps workloads. Until then its rows show on
  Platform. A renamed repo keeps its old name in `Former` (health's
  `gym-log`): rows written before the rename carry it, and without it its
  drift rows would land on Platform as unowned. Deploy rows go through
  `Apps.ParseDeploys`, which reads the old name as the slug so old and new
  deploys make one lane, and `/apps/<former>` and `/slo/<former>` redirect
  (303) to the slug. health runs on Google Cloud, so its row is its Azure standby's
  (`Standby`): only that app's deploys count there, and Delivery ships health's
  changes on release. Only the deploy query is required on the app pages; on Platform
  none is, and each failure renders a "couldn't read" card. The old
  `/deployments`, `/ops` and `/costs` (to `/overall`) redirect (303, not 301: browsers keep
  a permanent redirect for good). The session, cost-feed, vuln-feed and delivery-feed checks write a
  row every run, so Platform counts "no row in 48 hours" as a problem
  (`PagesController.AlwaysReport`) rather than leaving their section out.
- **SLOs are `/slo` (a tile per app) and `/slo/<slug>`** (`Slo.cs`,
  `Apps.SloReportFor`). Every SLI is good events over valid ones against a
  target in `Slo.Objectives`: availability (no 5xx) and latency (within
  `Slo.LatencyMs`, a literal in the KQL too) from `ContainerAppHTTPLogs`,
  only for apps with ingress (`App.Serves`); job runs from
  `ContainerAppSystemLogs_CL`; deploys from the shared deploy query. The
  window is a fixed rolling 28 days whatever the range (inside the Container
  Apps logs' 30-day retention), so the range picker is hidden there. Status
  reads only the error budget left (`Slo.AtRisk`); burn rates are shown,
  not alerted on. The HTTP query counts by hour and workload in KQL (a row
  per request is too many to fetch), but every ratio and budget is C#.
  The HTTP table is resource-specific (no `_CL`, no `_s`); its latency
  column is read as `DurationMs` with `column_ifexists`, so if the name is
  wrong the latency SLI reads "no data" rather than failing. Neither KQL is
  exercised by the tests; check them against the workspace. The home page
  reads the SLO queries too (`Queries.HomeQueries`), so the warm-up covers them.
- **Security is `/security` (a tile per repo, then per ZAP-scanned app) and
  `/security/<repo>`** (`Vulnerabilities.cs`). One query for the feed's
  rows (7 days) and one for security-testing's `scan_finished` lines
  (14 days, the passive scan is weekly), both fixed windows, so the range
  picker is hidden; the home page reads the first and the warm-up both
  (`Queries.WarmQueries`). The feed's table is read through a fuzzy union,
  so a workspace without it reads as no data. The latest complete run is
  picked in C# (`FeedRun.Latest`, shared with Delivery: the newest `run-complete` row's
  `RunUrl` and `TimeGenerated`, from this repo's own runs only), stale
  after 36 hours; a newer run with no closing row shows a "didn't finish"
  banner. With no complete run at all, every Security surface says there is
  no feed data, never anything that reads as clean. Waivers
  (`State == "accepted"`) are listed apart and never counted as open. An
  open Trivy row with a `CveId` and `Fixable` false is *waiting upstream*
  (`Finding.WaitingUpstream`): no fixed version is published upstream, so it is
  shown beneath, in a neutral colour, and never sets a repo's badge, its
  headline count, the summary's or home tile's critical and high, or (beyond
  a tiebreak) its order. Every other open finding is actionable
  (`RepoSecurity.Actionable`). The feed's run summary counts the same way, in
  `scripts/vulnerabilities-summary.jq`: change both together. ZAP
  tiles are the latest passive scan per target, from security-testing's own
  ZAP jobs only (`Vulnerabilities.ScanJobs`, by `ContainerJobName_s`, in the
  KQL and again in C#): any app could print a line that looks like one.
  Active scans are on demand and emailed, so they are left out. An alert
  link is rendered only when it starts with `https://github.com/`
  (`Vulnerabilities.SafeLink`). Repos are looked up case-insensitively, as
  GitHub's names are; one not in the latest run is a 404, and if the query
  failed the page says so instead. Neither KQL is exercised by the tests.
- **Delivery is `/delivery` (two tiles), `/delivery/shipped` and
  `/delivery/fixes`** (`Delivery.cs`), all one view over three queries: the
  delivery feed, and the deploy and vulnerability queries the other pages
  cache. A repo in `Apps.All` is an app, whether or not it has deploy rows,
  and `Delivery.Ship` decides when a change shipped. Changes released before
  an app's first recorded deploy ship on release. If the deploy query fails or
  returns nothing at all, everything is dated by its release and the page says
  so. A failed deploy stays open until the next good one, unless its repo has
  left `Apps.All`, or it is a target untried for 14 days while its repo has
  since deployed another (`Delivery.RetiredAfter`). The feed's window is 3 days, not
  Security's 7, because each run is a full snapshot held in memory. Missing
  data is null and reads "no data", never zero. The KQL is not exercised by
  the tests.
- **App errors are console-log lines** (`Errors.cs`): `ERROR` or
  `CRITICAL`, or a 5xx access line, grouped in C# by first line with
  UUIDs, hex ids, numbers and quoted values masked. The query caps each
  workload at `Errors.PerWorkload` lines (a literal in the KQL too) and
  returns its true total, so one crash loop can't crowd out other apps. App crashes come from the failed
  runs query, which reads apps as well as jobs. Neither KQL is exercised by
  the tests; check it against the workspace. Query strings are dropped as the
  lines are read (`Errors.Parse`), and a sign-in's code, state and secrets are
  masked in any other shape: a callback's carries the code. Ordinary ones
  ("status code=500") are kept, and the tests pin both. For
  the same reason `Program.cs` silences ASP.NET's request lines.
- **The Microsoft button links to `PUBLIC_URL`, not a relative path**: the app
  also answers on its azurecontainerapps.io address, where the flow's cookie
  would never reach the callback.
- **A Microsoft session is signed with `SESSION_KEY` and the passcode's key**,
  so rotating either ends it, and one key can't forge it. The object ID is in the
  signature, not the cookie, and is checked against the list on every request.
  Never set `COOKIE_SECRET` for it: that would sign everyone out.
- **CSRF is `Csrf` in `Web/Security.cs`, a port of appkit's `csrf.py`**
  (v0.8.0): the same `Sec-Fetch-Site`/`Origin` check, `__Host-csrf` cookie
  and `csrf_token` field. appkit is Python, so it can no longer be copied;
  a change to appkit's rules needs making here by hand, with a test in
  `CsrfTests`. Its middleware refuses cross-site POSTs, and the login form
  carries its `csrf_token`, which the login route checks before the
  passcode. A browser with no CSRF cookie at all is told sign-in needs
  cookies, not that the form expired. Route tests sign in through
  `TestApp.LogIn`, which reads the token from `GET /login`. The session
  cookie (`Session`) keeps the Python app's scheme exactly, so nobody was
  signed out by the cutover. ASP.NET's own antiforgery is not used.
- **The release shows beside the name** in the header of every signed-in
  page: `IMAGE_TAG`, trimmed, through `PageModel.Release`, beside (not
  inside) the home link in `Views/Shared/_Layout.cshtml`, and nothing when it is
  unset or blank. The sign-in page has no header, so it never shows. That is
  a choice about the page, not a secret, since `/healthz` reports the tag to
  anyone.
- **No Key Vault**: the passcode is the container app secret `passcode`,
  mapped to `APP_PASSCODE` by `make deploy`, the `/mcp` token the secret
  `mcp-token`, mapped to `MCP_TOKEN`, and the session key the secret
  `session-key`, mapped to `SESSION_KEY`. Blank `MCP_TOKEN` means `/mcp` is a 404.
- **`/mcp` is the dashboards as MCP tools** (`Web/EstateTools.cs`, README
  "Asking Claude about the estate"). The pages and the tools build from the
  same `Queries` specs and `Estate` builders, so they share the cache and
  never disagree; a new view's numbers go in `Estate` or the view's own class,
  not in a controller or a tool. Every value a tool sends is picked there by
  name, links only through `Vulnerabilities.SafeLink`, and error and
  failed-run samples only through `Redact.Sample` (first line, with
  addresses, user agents, credentials and query strings masked; a port of
  gcp-observability's, whose cases `RedactTests` carries). `days` takes only
  `Queries.Ranges`, so the tools add no cache entries the pages wouldn't.
  `McpGate` (in front of the SDK's `MapMcp`) checks the token before the
  method, compares UTF-8 bytes in constant time, and logs nothing.
- **`/readyz` fails without `WORKSPACE_ID`** unless `DEMO=true` is set:
  demo data in Azure is a misconfiguration. It is checked by the smoke test,
  not used as the readiness probe, so a slow workspace shows the app's error
  page rather than taking it out of rotation.

## Terraform layout

`terraform/` is a deployable root configuration with a partial `azurerm`
backend (`backends/dev.hcl`). File layout is enforced by
`scripts/check-tf-standards.sh` (shared verbatim with the other Terraform
repos): `locals`/`variable`/`output`/`data` blocks in matching files or
topic-scoped variants. Required inputs live in `variables.required.tf`.
`.terraform.lock.hcl` carries hashes for linux_amd64, linux_arm64 and
darwin_arm64. Only dev exists.

## CI

Every workflow is a thin caller of
[`jay-withers/workflows`](https://github.com/jay-withers/workflows), pinned by
SHA with the tag as a comment, the same set health uses:

- `ci-pre-commit` (`pre-commit / Pre-commit`), `ci-codeql` (C# and the
  workflows, build-mode none).
- `ci-terraform`: validate (`terraform / Terraform`), and a dev plan behind the
  always-reporting `terraform-plan` gate. The plan fails until the identity has
  Reader, i.e. until github-repos gives this repo `deploy_resource_groups`.
- `ci-dotnet`: obsview's build (warnings as errors), `dotnet format`,
  tests and coverage from `app/`, through workflows' `dotnet.yml`
  (`test / Test`, required, as ci-python's was).
- `ci-container-build`: builds `app/` (image `obsview`) behind the
  `container-build` gate, and checks the image's .NET runtime has the
  major.minor of the `dotnet` SDK `mise.toml` pins (workflows v1.39.0+;
  `mise.toml` is in its path filter).
- `cd-tag` → `cd-publish` (when `app/` changed) → `container-apps-deploy`,
  which deploys and smoke-tests `obsview`.
- `cd-terraform`: applies dev on merge, before the release deploys, unless the
  plan deletes or replaces anything: that waits for a run by hand. So removing
  a container app secret takes two PRs, the deploy that stops using it first.

Required checks are set in github-repos: `pre-commit / Pre-commit`,
`terraform / Terraform` and `test / Test`.

## Commit messages

Conventional Commits, enforced by commitlint. `no-commit-to-branch` blocks
direct commits to `main`.

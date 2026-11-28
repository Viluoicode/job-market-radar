# Job Market Radar

A public web view of engineering hiring trends, built on the
[Job Market AWS Pipeline](https://github.com/Viluoicode/Job-Market-Pipeline-cloud). The pipeline
collects postings from 36 company job boards every night and publishes Gold tables on AWS; Radar
loads them into Postgres and serves trends, published salaries and job search through an API.

The data is a sample of large international employers that post through public job-board APIs, many
of them with remote roles. It is not the whole labour market and not specific to Vietnam.

**Live: <https://d180f3m2fqs90s.cloudfront.net>** (skill trends, published pay by level, open roles).

> Status: Sprint 2 of 4 (public site on AWS, data refreshed every night). See [PLAN.md](PLAN.md).

## System overview

Radar is the application half of a two-repository system. The
[pipeline](https://github.com/Viluoicode/Job-Market-Pipeline-cloud) produces the data; **this repo
serves it.** The two share no code and never call each other. Their only interface is what the
pipeline publishes on S3: the Gold tables and the completion marker that pins one version of each.

```
 Job Market AWS Pipeline (AWS)                     Job Market Radar (this repo, .NET)
 ────────────────────────────────────────          ──────────────────────────────────────────
 36 job boards: Greenhouse, Lever, Ashby, Arbeitnow
      │ nightly, 01:00 UTC+7
      ▼
 Bronze ─► Silver ─► Gold (Iceberg on S3)
                     fact_job_posting, job_detail,
                     skill_demand, demand_by_role
      │
      ▼
 state/pipeline/latest.json  ─────────────────►  Radar.Loader
 (completion marker: one snapshot id per table)     reads the pinned snapshots through Athena
                                                    with the read-only reader role, writes
                                                    Postgres in one transaction
                                                      │
                                                      ▼
                                                  Postgres + pgvector ─► Radar.Api ─► Radar.Web
                                                  jobs, skills,          /api/trends    (Blazor)
                                                  job_skills,            /api/trends/salary
                                                  trend_snapshots,       /api/jobs
                                                  role_demands
```

| | Pipeline | Radar (this repo) |
| --- | --- | --- |
| Owns | Collection, cleaning, posting lifecycle, quality gates, skill and salary extraction, Gold | The Postgres copy, search, trends, CV matching, the public site |
| Runs | Step Functions on AWS, every night at 01:00 UTC+7 | Loader at 02:30 UTC+7 on a schedule; API on request |
| Interface | Publishes the columns listed in its [data dictionary](https://github.com/Viluoicode/Job-Market-Pipeline-cloud/blob/main/docs/data-dictionary.md) under "Downstream consumers" | Reads only those, at the pinned versions; fails at load time if one is missing |

Why the Loader goes through the marker and Athena instead of reading Parquet files:
[ADR 001](docs/adr/001-read-gold-through-athena.md).

**Example: a CV upload (planned, Sprint 3).** The request never reaches the pipeline; the postings
it needs are already in Postgres.

1. After each load, an embedding step stores a Bedrock vector of every active posting's
   description in `jobs.embedding` (HNSW index). The Loader clears the vector when a description
   changes, so only changed postings are embedded again.
2. `POST /api/cv/match` extracts the PDF's text and embeds it with the same model. The file itself
   is not stored.
3. It ranks active postings by vector similarity combined with full-text search (`search_vector`).
4. It compares the CV's skills with each posting's `job_skills`. Both use the pipeline's skill
   dictionary, so "missing Kubernetes" means the same thing on both sides.
5. It returns the best postings with their original `apply_url` and the skills most often missing.

### What the Loader guarantees

- **Radar reads only what the pipeline published.** The Loader trusts the completion marker only
  when Silver and the ingestion manifest name the same run, then queries each table
  `FOR VERSION AS OF` its pinned snapshot. It assumes the pipeline's read-only dashboard role, which
  cannot write to the lake or change the pipeline.
- **Loads are idempotent.** Jobs are upserted on the pipeline's `job_id`; a run already loaded is
  skipped; an identical row is not rewritten; an older snapshot never overwrites a newer one.
  Postings that leave the boards become inactive and keep their history.
- **The cache follows the data.** Every cache key starts with the latest loaded run, so the next
  load makes old responses unreachable without explicit eviction. A cache failure falls back to
  the database.

## On AWS

```
browser ─► CloudFront ─┬─ /*            S3: the Blazor site (private bucket)
                       └─ /api/*, /health  Lambda "api" (function URL, signed by CloudFront only)
                                              │ IAM token, SELECT only
schedule 02:30 ─► Lambda "export" ─► S3 snapshot ─► Lambda "load" ─► RDS PostgreSQL 16 (private)
                  (Athena, reader role)              (in the VPC)
```

- One address for site and API, so no CORS. The database has no public address and the VPC has no NAT;
  the Loader runs as two functions so that only the one inside the VPC talks to Postgres
  ([ADR 002](docs/adr/002-lambda-and-private-rds.md)).
- About $15 a month, almost all of it the database.
- Infrastructure: `infra/terraform` (applied by hand). Code: `scripts/package.ps1` then `scripts/deploy.ps1`,
  or the `deploy` job in CI on every push to `main` (GitHub OIDC, no stored keys).

## Run locally

Requirements: .NET SDK 10.0.300+, Docker, AWS credentials allowed to assume the pipeline's
dashboard reader role, and the pipeline repo checked out next to this one (for its Terraform outputs).

```powershell
docker compose -f infra/docker-compose.yml up -d
. .\scripts\gold-env.ps1 -PipelineRepo "..\Job Market AWS Pipeline cloud"
dotnet tool restore
dotnet run --project src/Radar.Loader             # migrates the database, then loads the latest Gold
dotnet run --project src/Radar.Api                # http://localhost:5297/scalar/v1
dotnet run --project src/Radar.Web                # http://localhost:5185, calls the local API
```

`--export-to file.json.gz` and `--load-from file.json.gz` run the two halves of the AWS Loader locally.

`dotnet run --project src/Radar.Loader -- --dry-run` reads Gold and prints counts without writing;
`--force` reloads a run that is already loaded.

Set `ConnectionStrings__Redis=localhost:6379` to use the Redis container; without it the API uses an
in-process cache.

If another Postgres already listens on 5432, start the container on another port and point both
programs at it:

```powershell
$env:RADAR_DB_PORT = "5433"
docker compose -f infra/docker-compose.yml up -d
$env:ConnectionStrings__Radar = "Host=127.0.0.1;Port=5433;Database=radar;Username=radar;Password=radar"
```

Measured load and API timings: [docs/benchmark.md](docs/benchmark.md).

## API

| Endpoint | Returns |
| --- | --- |
| `GET /api/trends?role=data-engineer&weeks=8&top=20` | Top skills of the latest day with job count, company count, share, and the weekly average share; postings per week |
| `GET /api/trends/salary?role=backend&currency=USD` | Published annual pay by title level (p25, median, p75 of range midpoints) plus how many postings it covers |
| `GET /api/jobs?q=kafka&role=data&remote=true&level=Senior&skill=spark&page=1` | Active postings ranked by full-text search (title, then company, then description) |
| `GET /api/roles` | Role families in the loaded data |
| `GET /health` | Status, latest loaded run and active job count |

`role` accepts the name, its slug or an unambiguous prefix; an unknown role returns 400 with the
list of known ones.

## Data and its limits

| Field | Source | Limit |
| --- | --- | --- |
| Role family | Pipeline title rules, one family per posting | About 62% of postings match none (sales, operations, ...) |
| Skills | Pipeline dictionary of 83 skills in title + description | A skill in an employer's standard text counts; `companyCount` shows concentration |
| Salary | Only what the job board publishes as data | About 38% of postings; 19% state it per year. Mostly large US tech employers, so not a market rate |
| Level | Radar title rule (Intern, Junior, Senior, StaffPlus, Lead) | No seniority word means `NotStated`, never a guessed mid-level. Lead and StaffPlus count only in technical titles, so a "Sales Manager" or "Staff Accountant" stays `NotStated` |

Levels with fewer than 5 salaried postings show a count but no percentiles.

## Tests

```powershell
dotnet test
```

Unit tests cover marker validation, pinned SQL, row mapping, level rules and the snapshot file (a changed
file is refused). Integration tests start `pgvector/pgvector:0.8.0-pg16` with Testcontainers and check
idempotent loads, deactivation, embedding reset, the read-only API role and every API endpoint; they are
skipped when Docker is not running and always run in CI. CI also checks the Terraform with `validate` and
Checkov.

## Layout

```
src/Radar.Domain          entities and the title-level rule
src/Radar.Infrastructure  EF Core model (Postgres, pgvector, full-text), migrations, IAM database login
src/Radar.Loader          Gold -> snapshot file -> Postgres; command line and the export/load Lambdas
src/Radar.Api             minimal API (Lambda or Kestrel), Redis/memory cache, OpenAPI + Scalar
src/Radar.Web             Blazor WebAssembly site: skill trends, pay by level, open roles
tests/Radar.Tests         xUnit, Testcontainers, WebApplicationFactory
infra/terraform           AWS: VPC, RDS, Lambda, S3, CloudFront, schedule, deploy role
infra/docker-compose.yml  local Postgres and Redis
scripts/                  Gold settings from the pipeline, package, deploy
```

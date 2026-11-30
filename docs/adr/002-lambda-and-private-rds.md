# ADR 002: Lambda behind CloudFront, private RDS, and a Loader split in two

Status: accepted, 27 Nov 2026

## Context

Sprint 2 puts Radar on a public address. The plan named AWS App Runner for the API and RDS for Postgres.
Three facts changed the plan:

- **App Runner closed to new customers on 30 April 2026.** This account had never used it, so it cannot
  create a service. AWS points to ECS Express Mode instead.
- **.NET 9 left support on 10 November 2026**, and Lambda's managed .NET runtimes are `dotnet8` and
  `dotnet10`. Radar moved to .NET 10 (LTS).
- **The budget is a student account's credit**, about $144 when this was decided, shared with the pipeline
  and other projects. The site has little traffic and one write per night.

The Loader needs two kinds of network access: Athena, S3 and STS (public AWS endpoints) to read Gold, and
Postgres to write it.

## Decision

1. **API on Lambda, behind CloudFront.** The ASP.NET Core API runs unchanged on Lambda
   (`AddAWSLambdaHosting`). Its function URL accepts only signed requests (IAM auth), and only CloudFront
   can sign them (origin access control). CloudFront serves the Blazor site from a private S3 bucket and
   sends `/api/*` and `/health` to the function: one origin, no CORS.
2. **RDS PostgreSQL 16 (`db.t4g.micro`) in private subnets** of a VPC with no internet gateway and no NAT.
   TLS is required. The API signs in as `radar_api` with a 15-minute IAM token: no password exists for it,
   and the role can only `SELECT`.
3. **The Loader runs as two functions.**
   - *export* (outside the VPC) reads the marker and the pinned Gold tables through Athena as the pipeline's
     read-only reader, and writes one gzip JSON snapshot to Radar's S3 bucket. The file carries the
     snapshot's fingerprint.
   - *load* (inside the VPC) starts on that file through the free S3 gateway endpoint, checks the
     fingerprint, migrates, and writes Postgres in one transaction.
   A schedule starts *export* at 02:30 UTC+7, after the pipeline's 01:00 run.
4. **The database owner's password is an environment variable of the load function**, encrypted at rest by
   Lambda and present in Terraform state (S3, encrypted). It never reaches the API.

## Consequences

- **Cost is about $21 a month** (measured 28 Nov 2026; estimated as 15 when this was decided), almost all of it the database (instance and 20 GB of storage). Lambda,
  CloudFront, S3 and the schedule stay within free tiers at this traffic.
- **No NAT gateway** (about $35 a month) and **no interface endpoints** (about $7 a month each). This is what
  the export/load split buys: one function in the VPC would need one or the other to reach Athena and STS.
- **Cold starts.** The first request after an idle period starts .NET and opens a database connection
  (measured in `docs/benchmark.md`). The API's cache is per instance, keyed by the loaded run, so it stays
  correct without a shared cache.
- **The snapshot file is a second contract** between export and load. It is versioned (`format: 1`) and
  verified by fingerprint, and both sides are the same assembly, deployed together.
- **Secrets Manager is not used** for the owner password, because reaching it from the VPC would need an
  interface endpoint. If Sprint 3 adds one (Bedrock), the password moves there.
- The account's Lambda concurrency limit is 10, so no function can reserve concurrency.

## Alternatives rejected

- **ECS Express Mode (Fargate + load balancer)**: no cold starts, but about $45–50 a month, so the credit
  would last about three months.
- **One Loader function in the VPC with a NAT gateway**: simplest code, but the NAT gateway alone would cost
  more than everything else together.
- **RDS with a public address**: removes the split, but exposes Postgres to the internet. A list of allowed
  addresses cannot work, because Lambda has no fixed address.
- **EC2 running Docker Compose**: cheapest (about $10 a month), but the OS patching, backups and TLS become
  Radar's job.
- **Neon or Supabase for Postgres**: near-free, but the data would leave AWS.

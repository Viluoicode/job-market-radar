# ADR 004: The CV upload runs in its own function, outside the VPC

Status: accepted, 29 Nov 2026

## Context

Matching a CV needs Bedrock (a public AWS API, for the embedding) and Postgres (private, reachable only inside a VPC
that has no NAT gateway, [ADR 002](002-lambda-and-private-rds.md)). One function cannot reach both without paid
networking: a Bedrock interface endpoint is about $9–10 a month per zone in ap-southeast-1, and the account was already
over its $10 monthly budget when this was decided.

A CV is also personal data, and a PDF from a stranger is untrusted input.

## Decision

The API package is deployed twice:

```
browser ─ POST PDF ─► CloudFront /api/cv/* ─► "cv"  (outside the VPC)
                                               PDF → text → skills (api) → Bedrock → vector
                                               │ lambda:InvokeFunction, POST /internal/cv/skills {text}
                                               │ lambda:InvokeFunction, POST /internal/cv/match {skills, vector}
                                               ▼
                                             "api" (in the VPC) ─► Postgres (SELECT only) ─► ranking, skill gap
```

- `cv` (`Radar__Mode=cv`) reads the PDF and calls Bedrock. It registers no database. Its role may invoke one Bedrock
  model and one function, nothing else.
- `api` (`Radar__Mode=api`) gains `POST /internal/cv/match` and, since 1 Dec 2026, `POST /internal/cv/skills`: the
  skills are part of what is embedded (ADR 003), and the dictionary is in the database. `cv` calls them with a Lambda
  invoke that carries an HTTP API event, so the same ASP.NET Core routing, JSON and tests apply.
- Locally one process does both halves (`Radar__Mode=all`).

**Why the internal endpoint is not public.** The function URL accepts only requests signed by this distribution.
CloudFront sends only `/api/*` and `/health` to `api`, and only with GET, HEAD and OPTIONS; the endpoint is POST-only.
The one CloudFront path that accepts POST, `/api/cv/*`, goes to `cv`, which does not have the endpoint. If it were
reached anyway, it only reads public postings.

**What happens to a CV.** Read in memory, at most 2 MB and 10 pages; the text goes to `api`
for its skills, and the latest job title with the skills to Bedrock (the text, when no title is recognised). Neither the
file nor the text is stored or logged. What was derived from it (vector, skill names, level, years, title, country) stays
in the instance's memory for up to 30 minutes under the file's SHA-256, so a repeat or a corrected level needs no second
model call. The database logs slow statements without their parameter values (`log_parameter_max_length = 0`), which
for a match are the vector and the skill names. A request that reaches another instance counts as a new upload.

**Upload format.** The body is the PDF itself, not a multipart form. When CloudFront signs a POST to a function URL,
the sender must state the body's SHA-256 (`x-amz-content-sha256`); the page computes it.

## Consequences

- No fixed cost. Each CV uses two Lambda slots of the account's ten for a moment.
- A parser bug triggered by a hostile PDF runs where there is no database and almost no permission.
- Two cold starts add up on the first request after a quiet period: 21–24 s before 30 Nov 2026 (`docs/benchmark.md`).
  The api function is compiled ahead of time and runs one match while it starts, and opening the CV page wakes the cv
  function (`GET /api/cv/status`, no model call, not counted). A schedule also calls both every five minutes: one match
  on api, the status on cv. It never calls Bedrock and stays in Lambda's free tier.
- **Model calls are capped.** Every upload costs a model call (about $0.0003). Each instance answers ten uploads a
  minute, but Lambda can run several instances and an in-memory limit cannot see the others. So a DynamoDB counter
  allows 200 uploads per UTC day over all instances (about $0.06 a day at most). `cv` is outside the VPC and reaches
  DynamoDB without new networking. One conditional update checks and counts, so concurrent uploads cannot pass the
  limit together. It runs after the file is read and before the model call, and it **fails closed**: no counter, no
  call. Setting the limit to 0 switches CV matching off without a deployment of code. One person can still use up
  the day for everyone; a limit per person is Sprint 4.

## Nightly embeddings

The export function (already outside the VPC) embeds postings, because `load` cannot reach Bedrock:

- A posting is embedded again only when its embedding text changes (SHA-256). The newest vectors are kept as a cache in
  the snapshots bucket, so a normal night embeds only new postings.
- The quota is 300,000 tokens and 200 requests a minute, and the whole sample is about 4.1 million tokens. Calls are
  paced at 240,000 tokens a minute and stop after seven minutes; engineering postings go first. The rest follows on
  the next export, and `load` adds missing vectors to a run it has already loaded.
- A Bedrock failure is logged as an error and never stops the nightly data refresh.

## Alternatives rejected

- **Bedrock interface endpoint:** simplest code, $9–10 a month for one zone.
- **NAT gateway:** about $35 a month.
- **The browser carries the vector** from `cv` to `api`: no function-to-function call, but the public API would accept
  arbitrary vectors and the page would need two requests.
- **A public RDS address:** see ADR 002.

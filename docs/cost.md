# Cost

What Radar costs to run. "Estimated" lines are computed from list prices and measured volumes, not from a bill; they are
replaced when a full month has been billed.

## Fixed, per month

| Item | USD | Basis |
| --- | ---: | --- |
| RDS `db.t4g.micro`, single AZ | 18.25 | Billed usage of 28 Nov 2026, before credits: $0.60 a day ($0.025 an hour) |
| RDS storage, 20 GB gp3 | 2.80 | Billed usage of 28 Nov 2026: $0.092 a day |
| Lambda, CloudFront, S3, EventBridge, logs | under 1 | Free tiers at this traffic |
| Networking (no NAT, no interface endpoints) | 0 | [ADR 002](adr/002-lambda-and-private-rds.md), [ADR 004](adr/004-cv-function-outside-the-vpc.md) |
| **Total** | **about 21** | Until 30 Nov 2026 this page estimated 15: the instance price was too low |

## Embeddings (Bedrock, Cohere Embed Multilingual v3)

List price $0.10 per million input tokens ([AWS Marketplace listing](https://aws.amazon.com/marketplace/pp/prodview-b24wpfklozupm),
read 29 Nov 2026; to be checked against the first bill).

| Item | Volume | USD |
| --- | --- | ---: |
| First embedding of all postings | 4.15 million tokens, estimated from 8,220 distinct texts (9,047 postings, 29 Nov 2026) at four characters a token | about 0.42, once |
| Measured on 30 Nov 2026: 3,360 texts and three CVs | 1.50 million tokens billed | 0.15 |
| A normal night | Only new or edited postings | to be measured |
| One CV | At most five pieces of 512 tokens | about 0.0003 |

Cohere models on Bedrock are sold through AWS Marketplace. Promotional credits may not cover Marketplace charges, so
this line can appear on the card even while the rest is covered by credit.

## Limits in place

- The export stops embedding after seven minutes and paces calls below the account quota.
- The keep-warm schedule calls api and cv every five minutes (17,280 short calls a month, no Bedrock): free tier.
- Each CV instance answers at most ten uploads a minute, and the same file is not embedded twice within 30 minutes.
- At most 200 CV uploads a UTC day over all instances (DynamoDB counter, `cv_daily_limit`): about $0.06 a day, or $1.80
  a month, if the limit is reached every day. The counter itself is one small write per upload.

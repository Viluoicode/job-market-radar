# Cost

What Radar costs to run. "Estimated" lines are computed from list prices and measured volumes, not from a bill; they are
replaced when a full month has been billed.

## Fixed, per month

| Item | USD | Basis |
| --- | ---: | --- |
| RDS `db.t4g.micro`, single AZ | about 11.7 | Estimated (list price) |
| RDS storage, 20 GB gp3 | about 2.8 | Estimated (list price) |
| Lambda, CloudFront, S3, EventBridge, logs | under 1 | Free tiers at this traffic |
| Networking (no NAT, no interface endpoints) | 0 | [ADR 002](adr/002-lambda-and-private-rds.md), [ADR 004](adr/004-cv-function-outside-the-vpc.md) |
| **Total** | **about 15** | |

## Embeddings (Bedrock, Cohere Embed Multilingual v3)

List price $0.10 per million input tokens ([AWS Marketplace listing](https://aws.amazon.com/marketplace/pp/prodview-b24wpfklozupm),
read 29 Nov 2026; to be checked against the first bill).

| Item | Volume | USD |
| --- | --- | ---: |
| First embedding of all postings | 4.15 million tokens, estimated from 8,220 distinct texts (9,047 postings, 29 Nov 2026) at four characters a token | about 0.42, once |
| A normal night | Only new or edited postings | to be measured |
| One CV | At most five pieces of 512 tokens | about 0.0003 |

Cohere models on Bedrock are sold through AWS Marketplace. Promotional credits may not cover Marketplace charges, so
this line can appear on the card even while the rest is covered by credit.

## Limits in place

- The export stops embedding after seven minutes and paces calls below the account quota.
- Each CV instance answers at most ten uploads a minute, and the same file is not embedded twice within 30 minutes.
- There is no shared daily cap on CV uploads yet (Sprint 4). At the account's limit of ten concurrent functions the
  worst case is about 100 uploads a minute: roughly $0.03 a minute, or $40 a day, until it is stopped by hand.

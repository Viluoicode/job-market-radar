# ADR 003: Rank postings for a CV by meaning and by words, merged

Status: accepted, 29 Nov 2026. The comparison with real vectors is still to be added (see "Open").

## Context

A CV has to be ranked against about 8,700 open postings. Two signals are available in Postgres:

- **Meaning:** the cosine distance between the CV's vector and each posting's vector (pgvector, HNSW index).
- **Words:** the skills found in the CV, searched in the postings.

## Decision

1. **Embeddings: Cohere Embed Multilingual v3 on Bedrock** (`cohere.embed-multilingual-v3`, 1,024 dimensions). The
   plan named Titan Text Embeddings V2, which Bedrock does not offer in ap-southeast-1. Cohere runs in the region,
   matches the existing `vector(1024)` column, and is multilingual, so a CV in Vietnamese can be compared with
   postings in English. Input is limited to 512 tokens: a posting is embedded from its title, company, skills and
   the start of its description; a CV is embedded from its latest job title and skills (see "The CV's side of the vector"), or, when no title is
   recognised, cut into up to five pieces whose vectors are averaged.
2. **Skills come from the pipeline's dictionary, not from a language model.** The pipeline publishes the regexes it
   matched postings with (Gold `skill_dictionary`), and Radar runs the same ones on the CV. "Kafka is missing" then
   means the same on both sides, costs nothing and is repeatable. Trade-off: a skill written another way is not
   found, and the page says so.
3. **Two lists of 50, merged by Reciprocal Rank Fusion** (`score = Σ 1 / (60 + rank)`): nearest vectors, and the
   full-text matches for the CV's skills (`websearch_to_tsquery`, any of them, `ts_rank`; titles weigh most). RRF
   needs no calibration between a distance and a text rank.
4. **Postings with the same company and title are shown once.** Employers list one job per city. Without this, four
   of the ten results for a data-engineer CV were the same job, and its missing skills were counted four times.

## Measured so far

On 9,047 postings of 26 Nov 2026 (local Postgres 16, pgvector 0.8.0), with invented CVs:

- **The .NET matcher agrees with the pipeline on 1,000 of 1,000 sampled postings** (1.2 s). The export repeats this
  check every night and logs an error above 1%.
- **Full text against skill overlap** for the word list, six skill sets. Overlap (cosine of the skill sets, rare
  skills weighing more) was expected to win, because full text splits "C++" and "C#" into `c`. It did not: full text
  put engineering titles first (Java, .NET, C++, data engineer), while overlap lifted postings with two or three
  skills in unrelated jobs ("Business Intelligence Manager", "Product Designer", "Developer Evangelist"). Full text
  has its own misses ("Account Executive (Remote from Net)" for .NET). It stays; the vector list is expected to push
  such titles down.
- Word list 26–114 ms, vector list through the HNSW index within the 70–250 ms of a whole warm request.

## The CV's side of the vector (1 Dec 2026)

The vector list was measured with the real vectors for the first time: 8,974 postings of 30 Nov 2026, 7,521 of them
with a vector, local Postgres 16 with pgvector 0.8.0. A data-engineer CV's 25 nearest postings included a Japanese Go
backend role, "VP, Enterprise" and "Marketing Recruiter". The index is not the cause: an exact search puts
the same postings on top. A whole CV and a posting's company introduction are both general prose, and they match each other.

Compared on the 29 invented CVs (`tests/Radar.Tests/Fixtures/cvs.txt`) whose title maps to one of the pipeline's role
families, the ten results of each, with the titles the reader really found (28 of 29). "Same role" is the pipeline's role
label; for a general software CV, backend and full-stack roles count too.

| CV embedded as | Meaning list: same role | Meaning list: listed skills in the CV | Merged result: same role | Merged result: listed skills in the CV |
| --- | ---: | ---: | ---: | ---: |
| Whole text (before) | 5.1 of 10 | 16% | 4.4 of 10 | 19% |
| Title and skills, else whole text (now) | 6.7 of 10 | 25% | 5.7 of 10 | 22–23% (two runs) |

Among the 17 of them that name a skill, plus the demo CV, merged results that list skills and share none with the CV
fell from 1.2 to 0.2 of ten.

Tried and left out, because the merged result did not improve: 100, 200 or 400 candidates per list instead of 50
(same role 5.3 to 5.5), and a 0.4 to 0.8 factor for postings that share no skill (5.7, as without). Embedding postings
from title and skills alone gave the meaning list 7.1 instead of 6.7; not worth embedding every posting again.

Limits: both the role label and the embedded text lean on the job title, so "same role" favours the new way, and the
skills are in the embedded text too. The order was not judged by a person. The CVs are invented. With 50 candidates per list a posting at the boundary can come or
go between two uploads, because the model's vectors differ slightly from call to call (cosine 0.99998).

## Open

- [x] The vector list with real embeddings: above.
- [ ] The word list ranks by how often skills are written, so "Application Support Engineer (SQL, Python)" is still
  fourth for a data engineer.

## Alternatives rejected

- **Titan V2 in us-east-1:** the CV's text would leave the region, and every request would cross the Pacific.
- **Claude Haiku for CV skills** (the original plan): tokens and one to three seconds per CV, different answers to the
  same CV, and the names would still have to be mapped to the dictionary.
- **OpenSearch for hybrid search:** a second data store that costs more than everything else together.

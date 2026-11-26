# Benchmarks

Numbers are measured, dated and tied to a setup. Rows marked "pending" need the local database.

## Loader (read side), 26 Nov 2026

Setup: laptop on a home connection in Vietnam, Gold in ap-southeast-1, run `d365bd5a`
(9,150 jobs, 849 skill-demand rows, 60 role-demand rows), `--dry-run`.

| Step | Time | Note |
| --- | ---: | --- |
| Athena execution, 3 pinned queries | 3.1 s / 1.5 s / 1.5 s | Engine time; 19.4 MB scanned by the jobs query |
| Download of the jobs result (56.7 MB CSV) | 24 s | About 2.3 MB/s |
| Whole dry-run, results paged through `GetQueryResults` | 58 s | |
| Whole dry-run, results read from the CSV file | 50 s | Same fingerprint `9635C2AAD96B48FA` |
| Whole dry-run, CSV, three queries in parallel | 54 s | No gain: the download dominates |

## Loader (write side)

| Measure | Result |
| --- | --- |
| First load into an empty database | pending (Docker) |
| Second load of the same run | pending: expected "already loaded", no writes |
| `--force` reload | pending: expected all rows unchanged |

## API

| Measure | Result |
| --- | --- |
| `GET /api/trends?top=20`, cold (cache miss) | pending |
| Same request, warm (cache hit) | pending |
| Top 20 skills of the latest week, SQL only | pending (goal < 50 ms) |

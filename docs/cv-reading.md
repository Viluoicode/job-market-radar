# What is read from a CV, and how well

Fields are read with rules (`src/Radar.Domain/CvProfile.cs`), in English and Vietnamese; skills with the pipeline's
dictionary.

| From the CV | Used for |
| --- | --- |
| The latest job title and the skills, as one vector (without a title: the first 10,000 characters or so) | The 50 postings closest in meaning |
| The pipeline's 83 skills named in the first 20,000 characters | The 50 best full-text matches, matched and missing skills |
| Level and country | Moving postings up or down |
| Years of work | Shown only; they count when the visitor types them |

Nothing here is a probability. The score orders postings; it is not a percentage of fit. The name, contact details and
employers are not read. What is read is shown on the page and can be corrected, which costs no second model call.

## How level, years and country change the order

The merged score of a posting ([ADR 003](adr/003-hybrid-search.md)) is multiplied; nothing is hidden.

- Same level 1.2; two or more steps away 0.6 (Intern, Junior, unnamed, Senior, then Staff or Lead). Most postings name no
  level and are left alone, as are CVs without one.
- Years typed by the visitor replace the level (under 2 years Junior, under 5 unnamed, under 8 Senior).
- A posting whose location names the person's country, or one of its known cities, 1.15.

The factors are a judgement, not fitted to data. On 9,047 postings of 26 Nov 2026 (local, vectors from a stand-in for
Bedrock), the levels of the ten results changed like this:

| CV | Without | With |
| --- | --- | --- |
| Junior data engineer | 3 Senior, 1 Staff | 3 Senior |
| Senior backend engineer, Germany | 6 Senior, 1 Staff; none in Germany | 9 Senior; 2 in Germany |
| Frontend intern | 3 Senior, 2 Intern | 2 Intern, no Senior |

## Accuracy of the fields

46 invented CVs with known answers (`tests/Radar.Tests/Fixtures/cvs.txt`). The first 30 were written before the rules: 15
to develop on, 15 held out. Every field was right on all 30, which says that the set was too easy, not that the reader is
good: one author wrote both. So 16 more were written to break it (odd headings, columns, unusual dates, rare titles) and
scored **once, before anything was changed for them**:

| Field, hard set, first run | Right | Wrong | Missed | Decision |
| --- | ---: | ---: | ---: | --- |
| Level | 15 | 0 | 1 | Moves postings |
| Country | 12 | 0 | 4 | Moves postings |
| Latest title | 10 | 2 | 4 | Shown; since 1 Dec 2026 part of the vector |
| Years of work | 2 | 13 | 1 | Not used unless typed |

The years were then made quieter, because a wrong number is worse than none: a stated number counts only in the opening
lines, dates only under a work heading, and a year without a month is its middle. On the same 16 CVs that gives 6 right, 3
wrong, 7 missed. Those CVs were used to decide the change, so this second result is not independent. The tests require the
two fields that move postings to have no wrong answer on the hard set.

Skills, five invented CVs: 43 of the 49 named were found and none was found wrongly. The six missed are not in the
pipeline's dictionary (RabbitMQ, CSS, HTML, Storybook, MLflow, Amazon S3).

## Known limits

- A wrongly read title (2 of the 16 hard CVs) now pulls the closest postings with it. The page shows the title but does
  not let it be corrected.
- No real CV has been used. The numbers describe invented text, mostly one column.
- Columns that a PDF mixes into one line, scanned CVs (refused), and languages other than English and Vietnamese.
- "No experience with Java" counts as Java, and a skill mentioned once weighs as much as the main one.
- The level is the word in the latest title; a CV without such a word has no level.
- About 35 countries and their best-known cities are recognised.

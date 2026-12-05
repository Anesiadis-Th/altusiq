# ADR-008: Flight Enrichment as a Nightly Next-Day Batch

## Status

Accepted, amended 2026-12-04 and 2026-12-05 (see [Amendments](#amendments-2026-12-04) and [Amendments](#amendments-2026-12-05)).

## Context

A closed flight persisted from the ingestion pipeline (see [ADR-007](007-flight-segmentation.md)) records where an aircraft *was* — its track points, last position, and last altitude — but not where it was *going*. The live OpenSky `/states/all` feed carries no route information: `origin_country` is the airframe's registration country, not a departure airport, and there is no destination field at all. To show departure and arrival airports on a historical flight, the flight must be enriched from a separate source after it closes.

OpenSky exposes this through its `/flights/*` endpoints, which return the estimated departure and arrival airport for each aircraft over a time window. Two properties of these endpoints shape every decision below:

1. **They are next-day batch.** OpenSky computes estimated airports by a batch process that runs after the fact. Only the previous day and earlier are ever available — a flight that closed an hour ago cannot be enriched until OpenSky's batch has processed it, which is the following day at the earliest. There is no live route lookup here.
2. **They bill from an independent credit bucket.** OpenSky tracks credits in three separate buckets — `/states/*`, `/tracks/*`, and `/flights/*` — each with a 4,000 credit/day quota for a standard authenticated user. Spending on `/flights/*` does not draw down the `/states/*` budget that the ~120s live poll depends on. Enrichment and live polling never compete for credits.

The core design question was how to spend the `/flights/*` budget to cover a full day's closed flights. The measured close rate is ~5,000 flights/day across several thousand distinct aircraft, and OpenSky offers two shapes of endpoint to enrich them.

## Decision

Enrichment runs as `FlightEnrichmentService`, an in-process `BackgroundService` that fires once at startup and then nightly at **04:00 UTC**, and enriches a whole day at a time using the `/flights/all` endpoint.

**Day-batch, not per-aircraft.** `/flights/all` returns every flight in a time window for a flat **4 credits per call**, capped at a 2-hour window per call. A full previous day is therefore ~12 calls ≈ **48 credits**, independent of how many flights closed that day. The service fetches the day into a `Dictionary<string, List<OpenSkyFlightInfo>>` keyed by ICAO address, then matches each pending flight to the leg with the greatest time-overlap against the flight's own open/close interval.

**Bounded, self-limiting eligibility.** A flight is eligible for an enrichment pass when it is closed, not yet enriched, older than `MinAgeMinutes` (240), within `MaxLookbackDays` (2) of today, and has had fewer than `MaxAttempts` (3) passes. Crucially, the eligibility cutoff is clamped to **today's midnight UTC** — a flight that closed earlier today is never eligible, because its batch data provably cannot exist yet. Each pass over a still-pending flight increments `EnrichmentAttempts`; after three no-match passes the flight is abandoned as permanently unenrichable (a genuinely uncovered GA/military flight, or one OpenSky's batch never resolved).

**Null-tolerant.** Estimated airports are frequently null even for covered flights. `DepartureAirport` and `ArrivalAirport` are nullable, a match on one but not the other is still recorded, and the frontend treats absence as a first-class "unknown" state rather than an error.

**Staggered before retention.** The nightly enrichment at 04:00 UTC runs two hours ahead of the retention purge at 06:00 UTC (see [ADR-006](006-storage-strategy.md)). The stagger enforces "enrich before purge" so a flight's airports are captured before it can ever be deleted, even though in practice the 2-day enrichment lookback and the 15-day retention window never touch the same rows.

## Alternatives Considered

**Per-aircraft enrichment via `/flights/aircraft`.** This endpoint returns one aircraft's flights and was the original implementation, but it costs **30 credits per call** — one call per aircraft. At 4,000 credits/day it covers only ~133 aircraft/day before the bucket is exhausted, against a daily volume of several thousand. Per-aircraft enrichment cannot cover a day's traffic within budget by a factor of ~30×. Day-batching the same coverage for ~48 credits is the entire reason the design switched.

**Live enrichment at flight close.** Not possible. OpenSky's route data does not exist for a flight until its next-day batch runs, so there is nothing to look up at close time. Next-day is inherent to the data source, not a design choice.

**A third-party live route source instead of OpenSky batch.** Live callsign→route lookups exist (the project uses adsbdb for the *live* panel), but those are crowdsourced static callsign mappings, not per-flight actuals — they cannot confirm which airports a specific historical flight actually used, and GA/charter/military callsigns return nothing. They complement enrichment for the live view; they do not replace the historical airport fields.

## Consequences

- Historical departure/arrival airports lag reality by at least a day and are frequently null. This is acceptable for an analytics/portfolio surface where the airports feed aggregate "busiest airports" and "top routes" charts over a 14 whole-UTC-day window ([ADR-013](013-analytics-presentation.md)), not a real-time operational display.
- Enrichment consumes ~48 credits of the 4,000/day `/flights/*` bucket on a full day, leaving the bucket almost untouched and the `/states/*` live-poll budget entirely unaffected.
- **Eligibility must exclude same-day flights, and this bit us.** Because the service also runs once at every startup, deploying three times in an afternoon originally ran three enrichment passes over that day's flights — every one a guaranteed no-match, because the data cannot exist yet — and each pass incremented `EnrichmentAttempts`. Three afternoon deploys permanently exhausted `MaxAttempts` on the day's flights *before their batch data was ever published*, so they were abandoned unenriched the next day when the data finally arrived. The fix clamps the eligibility cutoff to today's midnight UTC so same-day flights can never enter a pass, and skips the `MaxLookbackDays` window's most recent hours that a startup run before 04:00 UTC would otherwise reach into prematurely.
- **An all-empty day must not burn an attempt either.** OpenSky returns 404 (surfaced as an empty result) for any window whose batch it has not yet processed, so "batch not ready" is indistinguishable from "quiet day" at the row level — but a global `/flights/all` day with genuinely zero flights worldwide is impossible. The service therefore treats a day that returns zero legs across all windows as *not ready* and retries the whole date the next night without incrementing any attempts, rather than spending one of three attempts on data that has not landed.
- The startup run makes enrichment resilient to missed nightly windows (a restart near 04:00 UTC still gets a pass in), at the cost of the two failure modes above — both now guarded — that only a same-afternoon redeploy could trigger.
- The lessons above are really one principle: **never spend a bounded retry on data that cannot exist yet.** Attempt limits are for exhausting genuine uncertainty, not for outrunning a data source's publication schedule.

## Amendments (2026-12-04)

- **No flight was enriched.** On 2026-12-04 the table held 64,117 flights, back to 2026-11-19 under the 15-day retention, and none had an airport. The analytics overlay's airport and route charts were empty. Supabase's Postgres log showed why: at 04:00 UTC the update was refused with SQLSTATE 22001, "value too long for type character varying(4)". `DepartureAirport` and `ArrivalAirport` were sized for four-letter ICAO codes, and OpenSky's estimated airports are not always one; airfields without an ICAO code have longer identifiers. A date is saved in one `SaveChangesAsync`, so one long code rolled back the whole date, attempt counts included, and the same dates failed again every night.
- **Nothing reported it.** The service caught the exception and logged it, but EF first logged the failed command with the SQL of the whole batch, and `fly logs` keeps 100 lines. `/health` covers only the poller ([ADR-017](017-poller-liveness-health-check.md)). The unit tests never touch Postgres ([ADR-014](014-backend-test-seams.md)), so a column narrower than the data could only fail in production.
- **Fix.** The columns are 16 characters (`WidenFlightAirportCodes`). Codes are trimmed, and a code longer than the column is stored as unknown and named in a warning, so one value can no longer fail a date. A failed save logs the database's one-line message and moves on to the next date. EF's failed-command event is logged at Debug, so a batch failure no longer prints its SQL. The per-flight log line is gone; a full day was about 5,000 lines.
- **Tests.** Matching moved from the service into `FlightEnricher`, which needs no database. Seven tests cover the match, the overlap choice, no-match attempts, trimming and the length limit, and one pins the EF model's column width to the enricher's limit: the check that was missing. Removing the length guard, the trim, the attempt count or the overlap rule, or narrowing the column again, each turns the suite red.
- Same principle as above, from the other side: a bounded batch is only as strong as its worst row. Validate what a column cannot hold before the save, not after.

## Amendments (2026-12-05)

- **About 30% matched.** Once dates could save, enrichment matched 3,840 of the 12,579 flights that closed 2 to 4 December. The matching was not at fault. `/flights/all` returns only the legs that begin and end inside the requested window, not "every flight in a time window" as the Decision says. OpenSky's documentation does not state this; the data shows it. Flights that fit inside one of the twelve 2-hour windows matched 70%, flights that crossed a window boundary 2.7%. Flights that closed in the first hour of a window matched about 15%, in the second hour about 50%, and flights longer than 2 hours almost never.
- **Retries do not help.** The 3,127 flights of 3 December that missed were fetched again the next night, and 41 matched. A miss comes from the window layout, not from OpenSky publishing late.
- **Fix.** Windows are still 2 hours, OpenSky's limit, but one now starts every 30 minutes (`Enrichment:WindowStepMinutes`), from 22:30 the day before to 22:00 on the date. Every leg up to 90 minutes long that ends on the date fits inside one of them, and a leg of 90 minutes to 2 hours fits when it starts early enough in its half hour. A leg returned by several windows is kept once. `EnrichmentWindows` lays out the windows and `FlightEnricher.GroupByAircraft` merges the legs, and both are tested without OpenSky.
- **Expected effect.** On the same three days, the share of flights that fit inside some window rises from 29% to 61%, allowing OpenSky's first and last sighting up to 10 minutes beyond ours. The match rate should roughly double. That is an estimate until a few nightly runs confirm it.
- **Cost.** A date is 48 calls instead of 12, about 192 credits instead of 48. A pass counts towards `MaxAttempts` (3) when it saves, startup runs included, so a date costs at most about 576 credits over its life, and a day with several deploys stays well under the 4,000 daily `/flights/*` credits. Live polling is still unaffected.
- **Not fixed.** A leg longer than 2 hours can never fit inside a window, so `/flights/all` cannot return it. By our own sightings, 23% of these three days' flights were in the air longer than that, and OpenSky's legs often run a few minutes beyond ours. About two thirds of those 23% took off or landed in the region, where OpenSky's per-airport arrival and departure endpoints could cover them at a credit cost not yet checked. The rest are overflights, which only `/flights/aircraft` can name, at 30 credits each. For now they stay unknown. The same limit applies to any later reuse of this fetch, including labels for squawk events on long flights.
- A daily match rate hid what the hour of closing showed at once. Break a rate down by the choices the code makes, here the window, before treating it as a property of the data.

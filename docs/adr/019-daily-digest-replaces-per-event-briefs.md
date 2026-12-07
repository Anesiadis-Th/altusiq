# ADR-019: A Daily Digest Replaces Per-Event Model Briefs

## Status

Accepted 2026-12-04, not yet built. Replaces the per-event model brief of [ADR-018](018-emergency-squawk-events-and-investigation.md). The detector, the evidence snapshots, the data-only brief, the provider loop, the call budget and the output checks from ADR-018 all stay. Reverses two "Not doing" items in the [AI pipeline plan](../plans/ai-pipeline-plan.md): a daily LLM briefing, and squawk clustering.

## Context

ADR-018 shipped before the event volume was known, and said what each answer would mean: "If it shows dozens, the budget will spend by mid-morning and most events will carry deterministic briefs." Ten days of production data, from 2026-11-24 to 2026-12-04, give the answer.

- **Volume.** 1,257 confirmed events. Over the nine full UTC days from 2026-11-25 to 2026-12-03 the average was 123 a day, between 96 and 146. 671 were 7700 and 586 were 7600. OpenSky gives the United States as origin country for 1,033 of them.
- **How long the code was held.** 45% held it for exactly two polls, the minimum to be confirmed, which is two to four minutes. 34% held it for three to five polls and 21% for six or more.
- **Repeats.** On 15 occasions one aircraft produced more than one event in a day, 34 events in all. On 2026-12-04 ACA342 set 7600, and 32 minutes later 7700.
- **How many events the model saw.** `Llm:MaxCallsPerDay` is 40 and an investigation takes four to ten calls, so about eight events a day get a model brief. The budget is usually spent within two hours of 00:00 UTC. Every later event gets the data-only brief, so the clock decides which events the model sees. Over the ten days 62 events got a completed model brief, 5% of the total.
- **What the model added.** Since `investigate.v3` went live (Fly v77, 2026-12-01) there have been 15 completed briefs and 4 `invalid_output`. All four rejections were banned words that survived the one validation retry: "incident" three times in `recommended_follow_up`, each time as "incident reports", and "cause" once in an evidence line. They spent 29 calls and the events still ended with the data-only brief. The completed briefs restate the trail, the nearest airport and the METAR, and offer hypotheses the data cannot test. ADR-018 expected this: the reason for a code is not observable in this feed.

More per-event briefs cannot be bought at zero cost. The 15 completed v3 briefs averaged 10.1K input and 2.8K output tokens. 123 a day would be about 1.6M tokens, eight times Groq's free 200K tokens a day, and OpenRouter's free tier allows 50 requests a day.

A single event cannot show what a day can: which codes were held and which were transit-length, which aircraft set a code more than once or changed code, and, from the next-day batch of [ADR-008](008-flight-enrichment-strategy.md), where each flight ended up. Code can compute all of these, and a reader can check them.

## Decision

### Per-event briefs stop calling the model

Every new event gets the data-only brief, the one `uninvestigated` events carry today. The model briefs already stored stay, with their prompt version and the "AI-generated, unverified" label. The per-event path makes no model call, so it cannot spend the digest's budget.

### Outcome labels from the nightly batch

This is Step 1 of the plan. The nightly enrichment already downloads OpenSky's global `/flights/all` for the previous day and keeps only the Scandinavian matches. It will also label each event's flight in code: returned to origin, landed at the planned destination, landed elsewhere, or unknown. The planned destination is the [adsbdb](012-live-route-lookup.md) route for the callsign. With no route, or a route that does not fit the observed trail, the label is unknown rather than a guess. The batch adds no credits, but it holds only legs that begin and end inside a 2-hour window ([ADR-008](008-flight-enrichment-strategy.md), amendment 2026-12-05), so an event on a longer leg needs a per-aircraft call within a daily credit cap or stays unknown (plan Step 1).

### One digest a day, after the batch

A background job runs once a day, after the 04:00 UTC enrichment, and writes the digest for the previous UTC day.

1. **Code builds the day table:** counts by code and hour, hold durations, repeats and code changes, and outcome labels. It ranks candidate events by rules that need no model: held longer, changed code, repeated, or ended somewhere other than planned. Only the top candidates reach the model in full; the rest are counts. This keeps each request inside Groq's 8K tokens a minute.
2. **The model chooses** which candidates to look into, calls the existing tools on them (trail, nearest airports, METAR, route), and writes the digest: a short account of the day, a few notable events each tied to an event id, and what was most likely transit or noise.
3. **Code checks the reply** with the rules from ADR-018: the schema, the banned words, and groundedness against the day table and the tool outputs. Every event id must belong to that day.
4. **Code writes the fixed wording itself.** What could settle an event is the same for every event, an operator or aviation authority statement, so code writes that line instead of asking the model for it. Three of the four v3 rejections were in that field.
5. **Code writes a data-only digest** from the day table if the model fails or the budget is spent. Every day has a digest; only the prose is optional.

If OpenSky has not yet published the day's batch, which ADR-008 notes can happen a night late, the digest is written without outcome labels and says so, rather than waiting on data that may not exist yet.

One digest is a tool loop about the size of one per-event investigation. The 40-call daily cap stays and leaves room for a retry on the fallback provider.

### A digest of yesterday, not a live view

The digest has its own page and API endpoint, under the same "AI-generated, unverified" label with the model name and prompt version. It describes the previous day from public position data. It is called a digest rather than news because it reports what the feed showed, not what happened on board.

## Alternatives Considered

**Keep per-event briefs and rank which events get the budget**, for example 7700 before 7600 and held codes before transit-length ones. That removes the clock from the choice, but it is still about eight events a day, each in isolation and without an outcome. The ranking survives as the first step of the digest.

**Raise the budget.** Not possible at zero cost: about 1.6M tokens a day against a free 200K.

**A digest every few hours, or "today so far".** Outcomes are not known until the next-day batch, so a same-day digest could only restate counts, and more runs spend more of the per-minute limit. Possible later, once the daily version is measured.

**Summarise the per-event briefs.** That needs the per-event briefs, which are what cannot be afforded.

**A local model for per-event briefs.** The Fly machine has one shared CPU and 1 GB of memory, which cannot run a model of useful size. Local models remain an eval-time comparison (plan Step 2).

## Consequences

- The plan's "Not doing" list rested on the assumption of few events: "squawk clustering (too few events)" and "a daily LLM briefing". Measurement overturned it, and the plan now points here.
- New events carry no model text. The model's work is in one place a day, and that place can be checked against outcomes.
- Plan Step 1 changes its target. Its trajectory scoring compared a prediction with the outcome, but the digest is written after the outcome is known, so there is nothing to predict. The labels become facts the digest must agree with, checked in code.
- Outcome labels inherit three weaknesses. OpenSky's estimated airports are often null (ADR-008), `/flights/all` never returns a leg longer than 2 hours, and adsbdb routes can be wrong for callsigns that charter and business operators reuse: on 2026-12-02 EJA862's route read KPDK to KAPF while the aircraft flew east over Pennsylvania, and the v3 brief repeated it. A label needs a route that fits the trail.
- The labels depend on the enrichment job, which had never saved a row: its airport columns could not hold OpenSky's longer airfield codes. That was fixed on 2026-12-04, and overlapping windows raised its match rate from about 30% to 55 to 60% on 2026-12-05 (ADR-008).
- Evals: the per-event replay gate stays while the digest reuses its code. Digest cases are recorded days (day table, tool outputs, model reply), replayed in CI the same way.
- 7500 events stay out of the digest, as they stay out of investigation.
- The volume was measured over ten days, not the two to three weeks the plan asked for. The decision does not depend on the exact figure: the budget covers about eight per-event briefs a day, and every full day so far has had more than 90 events.

## Amendments (2026-12-07)

- **What "fits" means.** The nightly run now stores each event's OpenSky leg (ADR-008), so a route is checked against the leg's estimated airports instead of the trail's shape. A route fits when its destination is the leg's arrival or its origin is the leg's departure. `EventOutcomeLabeler` applies, in order: no leg or no arrival airport gives unknown; the same departure and arrival airport gives returned to origin, route or not; no route gives unknown; an arrival at the route's destination gives planned destination; a departure other than the route's origin gives unknown; otherwise the flight left as listed and landed elsewhere.
- **Private strips.** OpenSky names the airfield nearest the leg's last sighting, so a leg that ends where coverage ends can "arrive" at a private strip: AAY417, listed Cincinnati to Punta Gorda, arrived at GA35 in Georgia. An arrival outside the embedded airport index, the public airports the map shows, stays unknown instead of elsewhere.
- **First numbers.** 305 events of 5 and 6 December ended before 22:00, 106 of them 7500 and hidden. Of the 199 visible: 17 returned to origin, 9 planned destination, 3 elsewhere and 170 unknown. Of the unknown, 124 had no leg in the batch, 22 a route that fit neither end, 19 no route, 3 no arrival airport and 2 a private strip. A label is known for 15% of visible events and 39% of those with a leg.
- **Elsewhere is not a diversion.** BAW892 left Heathrow listed for Sofia and landed in Munich. UPS526 and DAL2258 also left as listed and landed elsewhere, which fits adsbdb listing another leg of the same flight number as well as it fits a diversion. The digest treats elsewhere as a reason to look at the trail, and names the listed and the estimated airport instead of saying the flight diverted.
- **Labels are computed, not stored.** The labeller reads stored fields, so a rule change applies to past events without a migration. The Step 1b day table is its first reader.

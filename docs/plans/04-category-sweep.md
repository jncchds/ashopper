# Category sweep: prices without pasted links, on Docker + PostgreSQL (2027-01-01)

## Context
Tracked links (plan 03) need someone to paste a URL per product. The user asked for ways to get PC hardware prices
without targeted URLs, and to run it on Docker + PostgreSQL for now. Shops' category pages list a page of products
with prices and key specs per request, so reading them is cheaper for the shop than visiting every product page.

## Probe results (2027-01-01, GPU category, honest User-Agent)
| Shop | robots.txt | Result |
|---|---|---|
| x-kom.pl | category pages allowed | 30 per page; JSON state with price, stock, manufacturer code, specs |
| morele.net | allowed | 30 per page; JSON list + HTML cards with specs, manufacturer code in the name |
| mediamarkt.pl | allowed, including `?page=`; filters and sorting aren't | 12 per page; EAN, seller, a few specs |
| proline.pl | allowed | prices in HTML only. Not built |
| hotline.ua (UA) | allowed | price range across shops per product. Not built |
| mediaexpert.pl, oleole.pl, komputronik.pl | allowed or not checked further | 403 + bot challenge: left alone |

The shops' terms of service were not reviewed.

## Decisions
- **This relaxes plan 03's "no crawling" rule** to a fixed list of six category pages per shop (`ListingStore.Categories`)
  and their pagination. No links are followed and no search or filter URLs are used. Everything else stays: honest
  identity, robots.txt, ≥ 20 s + jitter per host shared with the link scraper, no retries, no way around challenges.
- **One `IPriceSource` per shop** (`x-kom-listing`, `morele-listing`, `mediamarkt-listing`), off by default
  (`Sources:Listings:Enabled`) and on in Docker Compose, once every 24 h. At the time of writing that is about
  410 pages a day over the three shops, up to 1.5 h for the slowest.
- **Sources run in parallel, merging doesn't.** Discovery waits most of the time; catalog merging takes a lock so two
  shops can't create the same product twice.
- **Incomplete sweeps are normal.** A block or error ends the category with `DiscoveryIncompleteException`: prices read
  so far are saved, and unseen offers are not marked as gone.
- **Specs** come from the page (`ListingSpecs`), or from a CPU's model number for the socket. Unknown stays unknown.
  Laptop RAM, UPS units and external drives are dropped.
- **Merging** uses EAN, then manufacturer code, then brand + model, but never when both sides have different codes.
- **Marketplace sellers** are stored in `Offer.Seller`. The shop is still the site where you'd buy.
- **PostgreSQL replaces SQL Server** with one new initial migration. There is no data migration from an old local database.

- **One Docker image** (`jncchds/ashopper`, root `Dockerfile`), asked for after the first version had three: the API serves
  the UI, migrates and runs collection in the background. Published to Docker Hub from `main`; tests, image and
  description are independent jobs. Without nginx in front it
  ignores `X-Forwarded-*`, or anyone could dodge the login rate limit. The separate images stay for the Azure setup.

## First live run (2027-01-01)
x-kom answered with a bot challenge (403) after 11 category pages at the 20-30 s pace (after about 8 manual probe pages the
same day), so its host is backed off for 24 h, which also pauses tracked x-kom links. Nothing tries to get past that.
Because of it, the next run starts with the categories missed last time, and the 24 h pause counts from the end of a run.

MediaMarkt serves at most 30 pages (360 products) per category and then repeats page 1, whatever its page count says. The
sweep stops there, so about half of its RAM and a part of its motherboards, PSUs and SSDs are not covered.

## x-kom, slower (2027-01-02)
Its six categories have 110 pages. They are now read 6 a day, 3 minutes apart, one category after the other, which takes
about 18 days. Its prices count for 21 days instead of 2, otherwise they would be missing from list totals most of the time.
The cost: a list can show an x-kom price that is up to three weeks old, and an item that sold out since.

## Follow-ups
- MediaMarkt: add sub-categories, if it has them, to get past 30 pages.
- x-kom: if it blocks the slow pace too, drop its sweep and keep tracked links, or ask for a feed.
- Azure: `infra/` still creates an Azure SQL database, which the app can no longer use. Pick a PostgreSQL host or bring
  SQL Server back as a second provider before deploying.
- Show `Offer.Seller` in the UI.
- Bookmarklet for whole category pages (Media Expert, OleOle), then hotline.ua and proline.
- MediaMarkt often leaves out wattage, sockets and manufacturer codes, so its products match fewer requirements and
  rarely merge with other shops'. An open parts catalogue (BuildCores OpenDB, non-commercial licence) could fill gaps.

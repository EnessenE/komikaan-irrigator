# Changelog

All notable changes to this project will be documented in this file.

[0.9.1] - 20-12-2026
### Added
- Map `TripDescriptor.start_date` into `trip_updates.start_date` and `trip_updates_stop_times.start_date`, so the read functions can tell the update for one service date from the update for another. OpenOV publishes the same trip once per service date (entity ids such as `20261220:399210348` and `20261221:399210348`); without the column the stop/departure queries could not tell them apart and multiplied every stop (an 11-stop trip rendered as 44 rows, half reported as skipped because the next day's times are +24h)

### Fixed
- Alerts no longer flap: `ProcessAlertUpdateAsync` committed alerts, active periods and informed entities as one unit of work, so a single deadlock on `alert_entities` (seen in production) rolled the whole feed back. The alerts kept their old `last_updated`, the every-minute cleanup removed them after five minutes and the next poll re-created them - which filled the alert change history with created/deleted pairs for every alert of a feed at once (427 OpenOV alerts twice a day). Alerts and periods now commit first and the informed entities afterwards, so a deadlock there only costs the agency/route/trip/stop links until the next poll
- Deadlocks (40P01) and serialization failures (40001) are retried up to three times; they are expected while several feeds insert into the realtime tables and the cleanup job deletes from them
- An existing active period is updated instead of being ignored (`ON CONFLICT DO NOTHING` froze the first period we ever saw once the cleanup stopped pruning periods on its own timer), keeping the original start for ongoing periods that send a rolling `now`

[0.9.0] - 28-11-2026
### Changed
- Dependency updates: Dapper 2.1.89 -> 2.1.100, Npgsql 10.0.3 -> 11.0.0 (dropped the now-redundant Npgsql.DependencyInjection package; Npgsql 11 ships the DI extensions itself), protobuf-net 3.4.40 -> 3.4.51, RabbitMQ.Client 7.2.2 -> 7.3.0, Serilog.AspNetCore 10.0.0 -> 11.0.0

[0.8.0] - 15-11-2026
### Changed
- Map the GTFS-RT `VehicleDescriptor` (vehicle id, label, license plate) from vehicle positions into the database, so the API can expose which vehicle is driving a trip
- Bump komikaan.GTFS to 4.5.0

[0.7.2] - 14-11-2026
### Fixed
- geops.ch alerts feed failing to parse with `Invalid wire-type (String)`: opentransportdata.swiss sends `TripDescriptor.modified_trip` (field 7) as a plain trip-id string instead of a `ModifiedTripSelector` message, which protobuf-net cannot parse. Bumped komikaan.GTFS to 4.4.2, which captures field 7 as raw bytes (`ModifiedTripRaw` / `ModifiedTripId`).

[0.7.1] - 14-11-2026
### Fixed
- GTFS-RT feeds failing to parse with ProtoBuf errors (`Invalid field in source data: 0`, `Invalid wire-type`) because a manually added `Accept-Encoding: gzip, deflate, br` header made servers return compressed bytes that the HttpClient never decompressed. The default client now uses a `SocketsHttpHandler` with `AutomaticDecompression = All`, and the non-protobuf sanity check detects gzip/zlib/zstd payloads by magic bytes.

[0.7.0] - 14-11-2026
### Changed
- Bump all NuGet dependencies to their latest versions
- Remove unused DapperExtensions and NetTopologySuite.Core dependencies (drops the vulnerable transitive Oracle.ManagedDataAccess.Core flagged by NU1903)

[0.6.2]
[0.6.1]
### Changed
- Include 'Type' in dictionary key

[0.6.0]
### Added
- ETag caching and conditional GET (If-None-Match) for feed downloads.
### Changed
- Request compressed responses via `Accept-Encoding` (gzip, deflate, br).
- Process suppliers concurrently with individual `PollingRate` settings.
- Default `PollingRate` to 10 minutes when not set and log a warning.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

[0.5.7]
[0.5.6]
[0.5.5]
[0.5.4]
### Changed
- Attempt to fix vehicle parsing

[0.5.3]
### Changed
- Vehicle related metrics

[0.5.2]
### Added
- Support type for clearly distinguishing feed types
### Changed
- Dont show counter metrics for irrelevant feeds

[0.5.1]
### Added
- Support type for clearly distinguishing feed types
### Changed
- Dont show counter metrics for irrelevant feeds

[0.5.0]
### Changed
- Upgrade to .NET 10
- Add metrics support

[0.4.4]
### Changed
- Fix DBConnections not properly being closed

[0.4.2]
### Changed
- Nullables in TripUpdates
- Filter alerts by not removing them from the existing list

[0.4.1]
[0.4.0]
### Added
- Proper support for alerts entities
### Changed
- Remove bloated
- Changed to Komikaan.GTFS instead of gtfsrealtimebindings
- Refactored some code
- Remove GUID internal IDs for some entities

[0.3.14]
### Added
- Log important things
### Changes
- Cancel realtime requests in the foreach if we are stopping

[0.3.12]
### Changed
- Catch OverflowException

[0.3.11]
### Changed
- Some basic alert support rewritten
- Catch ProtoExceptions

[0.3.10]
[0.3.9]
### Changed
- Catch exceptions thrown during lookup of realtime feeds

[0.3.8]
### Changed
- Get times from UTC (8)
- 
[0.3.7]
### Changed
- Get times from UTC (2)
- Dont crash on HTTP timeout

[0.3.6]
[0.3.5]
### Changed
- Get times from UTC

[0.3.4]
### Changed
- Actaully publish the /health endpoint

[0.3.3]
### Added
- Catch database exception
- Database healthchecks
### Changed
- Allow empty stop time updates for a trip update preventing a crash

[0.3.2]
### Changed
- Fix updates being written away under the same supplier

[0.3.1]
### Changed
- Fix time parsing if value is empty

[0.3.0]
### Added
- Scope logging
- Retrieve realtime data feeds from database

[0.2.0]
### Added
- Basic retrieval of positions and tripupdates and saving into the database
- Temporarily removed alerts code
- Add user agent

[0.1.0]
### Added
- Basic retrieval of positions and tripupdates and saving into the database
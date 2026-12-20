using Dapper;
using Npgsql;
using ProtoBuf;
using System.Data;
using System.Diagnostics;
using komikaan.Irrigator.Extensions;
using static Dapper.SqlMapper;
using komikaan.Irrigator.Models;
using komikaan.GTFS.Models.RealTime.Models;
using komikaan.GTFS.Models.RealTime.Enums;

namespace komikaan.Irrigator.Services
{
    // This entire class needs a massive refactor
    public class GTFSRealtimeRetriever : BackgroundService
    {
        private readonly ILogger<GTFSRealtimeRetriever> _logger;
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _config;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _etagCache = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        private readonly NpgsqlDataSourceBuilder _dataSourceBuilder;
        private readonly NpgsqlDataSource _dataSource;

        public GTFSRealtimeRetriever(ILogger<GTFSRealtimeRetriever> logger, IConfiguration config, HttpClient httpClient)
        {
            DefaultTypeMap.MatchNamesWithUnderscores = true;

            _logger = logger;
            _httpClient = httpClient;
            _config = config;
            _dataSourceBuilder = new NpgsqlDataSourceBuilder(config.GetConnectionString("gtfs"));
            _dataSourceBuilder.MapComposite<PsqlTripUpdate>("trip_update_type");
            _dataSourceBuilder.MapComposite<PsqlAlertUpdate>("alert_update");
            _dataSourceBuilder.MapComposite<PsqlStopTimeUpdate>("trip_update_stop_time_type");
            _dataSourceBuilder.MapComposite<PsqlPositionUpdate>("position_entity_type");
            _dataSourceBuilder.MapComposite<PsqlAlertEntity>("alert_entity_type");

            _dataSource = _dataSourceBuilder.Build();

            _httpClient.DefaultRequestHeaders.Add("User-Agent", "irrigator/reasulus.nl");
            // Accept-Encoding is managed by the handler via AutomaticDecompression (see Program.cs);
            // adding it manually would make the server compress responses without the client decompressing them.
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                // Start a dedicated loop per supplier so each can poll at its own `PollingRate` concurrently.
                var realtimeFeeds = await GetFeedsAsync();
                _logger.LogInformation("Starting concurrent processing for {amount} feeds", realtimeFeeds.Count);
                MetricsService.ActiveFeedsCounter.Add(realtimeFeeds.Count);

                var supplierTasks = realtimeFeeds.Select(feed => Task.Run(() => SupplierLoop(feed, stoppingToken), stoppingToken)).ToArray();

                // Wait until cancellation; individual supplier loops honour the token.
                await Task.WhenAll(supplierTasks);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Something went horribly wrong, force halted processing and not continueing due to poor implentation");
            }
            _logger.LogInformation("This line indicated the program will stop processing from this point forward");
        }

        private async Task RunFeedImport(RealTimeFeed feed, CancellationToken stoppingToken)
        {
            try
            {
                await FeedImport(feed);
            }
            catch (HttpRequestException exception)
            {
                _logger.LogError(exception, "Failed to write away exception");
                if (exception.StatusCode != null)
                {
                    var code = (int)exception.StatusCode;
                    if (code >= 400 && code <= 499)
                    {
                        _logger.LogError("Unaccepted error, crashing loop");
                        throw;
                    }
                }
            }
            catch (NpgsqlException exception)
            {
                _logger.LogError(exception, "Database failure while importing");
            }
            catch (IOException exception)
            {
                _logger.LogError(exception, "Failure while trying to process the file");
            }
            catch (TaskCanceledException exception)
            {
                _logger.LogError(exception, "Failure while trying to process the file");
            }
            catch (ProtoException protoException)
            {
                _logger.LogError(protoException, "Failed to parse file, a corrupted file may have been processed");
            }
            catch (OverflowException overflowException)
            {
                _logger.LogError(overflowException, "Failed to parse file, a corrupted file may have been processed");
            }
        }

        private async Task<List<RealTimeFeed>> GetFeedsAsync()
        {
            try
            {
                await using var connection = await (_dataSourceBuilder.Build()).OpenConnectionAsync();
                var data = await connection.QueryAsync<RealTimeFeed>(
                @"select * from get_all_realtime_feeds()",
                    commandType: CommandType.Text
                );
                return data.ToList();
            }
            catch (NpgsqlException exception)
            {
                _logger.LogError(exception, "Failed to lookup realtime feeds");
                return new List<RealTimeFeed>();
            }
        }

        private async Task SupplierLoop(RealTimeFeed feed, CancellationToken stoppingToken)
        {
            using (_logger.BeginScope(new { Supplier = feed.SupplierConfigurationName, Type = feed.Type }))
            {
                if (feed.PollingRate == TimeSpan.Zero)
                {
                    feed.PollingRate = TimeSpan.FromMinutes(10);
                    _logger.LogWarning("Polling rate isn't set for {supplier}, defaulting to {interval}", feed.SupplierConfigurationName, feed.PollingRate);
                }
                _logger.LogInformation("Started supplier loop (interval {interval})", feed.PollingRate);
                while (!stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        if (feed.Enabled)
                        {
                            await RunFeedImport(feed, stoppingToken);
                        }
                        else
                        {
                            _logger.LogInformation("Skipped as it's disabled");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unhandled exception in supplier loop");
                    }

                    try
                    {
                        await Task.Delay(feed.PollingRate, stoppingToken);
                    }
                    catch (TaskCanceledException)
                    {
                        // ignore and allow loop to exit
                        break;
                    }
                }
                _logger.LogInformation("Supplier loop ending");
            }
        }

        private async Task FeedImport(RealTimeFeed feed)
        {
            //TODO: Figure out scaling how to factor in supplierconfigurations for many feeds
            //TODO: Actually scale this in all directions
            //TODO: what is this mess i made

            var request = new HttpRequestMessage(HttpMethod.Get, feed.Url);

            if (!string.IsNullOrWhiteSpace(feed.Header))
            {
                request.Headers.Add(feed.Header, feed.HeaderSecret);
                _logger.LogInformation("Added header {name} to the request", feed.Header);
            }

            // If we have a cached ETag for this supplier+type, send it so the server can return 304 Not Modified
            var etagKey = $"{feed.SupplierConfigurationName}|{feed.Type}";
            if (_etagCache.TryGetValue(etagKey, out var cachedEtag) && !string.IsNullOrWhiteSpace(cachedEtag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", cachedEtag);
                _logger.LogDebug("Added If-None-Match header for {supplier} (type {type})", feed.SupplierConfigurationName, feed.Type);
            }

            var downloadStopwatch = Stopwatch.StartNew();
            var response = await _httpClient.SendAsync(request);
            downloadStopwatch.Stop();

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                var tags = MetricsService.CreateFeedTags(feed);
                MetricsService.FeedDownloadCounter.Add(0, tags);
                _logger.LogInformation("Feed not modified since last fetch (304)");
                return;
            }

            if (response.IsSuccessStatusCode)
            {
                // Cache ETag for future If-None-Match requests
                try
                {
                    var respEtag = response.Headers?.ETag?.Tag;
                    if (!string.IsNullOrWhiteSpace(respEtag))
                    {
                        _etagCache.AddOrUpdate(etagKey, respEtag, (k, v) => respEtag);
                        _logger.LogDebug("Cached ETag for {supplier} (type {type}): {etag}", feed.SupplierConfigurationName, feed.Type, respEtag);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to cache ETag");
                }
                var tags = MetricsService.CreateFeedTags(feed);
                MetricsService.FeedDownloadCounter.Add(1, tags);
                MetricsService.FeedDownloadDurationMs.Record(downloadStopwatch.ElapsedMilliseconds, tags);

                _logger.LogInformation("Downloaded pb.");
                
                // Start processing timer
                var processingStopwatch = Stopwatch.StartNew();
                FeedMessage? feedMessage = null;
                try
                {
                    var content = await response.Content.ReadAsByteArrayAsync();
                    if (LooksLikeNonProtobuf(content, out var sample))
                    {
                        _logger.LogError("Downloaded content did not appear to be protobuf; skipping parse. Content sample: {sample}", sample);
                        MetricsService.FeedDownloadFailureCounter.Add(1, tags);
                        return;
                    }

                    using var ms = new System.IO.MemoryStream(content);
                    feedMessage = Serializer.Deserialize<FeedMessage>(ms);
                    _logger.LogInformation("Parsed pb.");
                }
                catch (ProtoException protoException)
                {
                    _logger.LogError(protoException, "Failed to parse file, a corrupted file may have been processed");
                    MetricsService.FeedDownloadFailureCounter.Add(1, tags);
                    return;
                }

                if (feedMessage == null)
                {
                    MetricsService.FeedDownloadFailureCounter.Add(1, tags);
                    return;
                }
                var _feedMessage = feedMessage!;

                var missedIds = feedMessage.Entities.Count(x => x.Id == null);
                if (missedIds > 0)
                    MetricsService.MissingIDsCounter.Add(missedIds, tags);
                
                var alertCount = feedMessage.Entities.Count(x => x.Alert != null);
                var vehicleCount = feedMessage.Entities.Count(x => x.Vehicle != null);
                var tripCount = feedMessage.Entities.Count(x => x.TripUpdate != null);

                _logger.LogInformation("Entities: {cnt}", feedMessage.Entities.Count);
                _logger.LogInformation("Alert: {cnt}", alertCount);
                _logger.LogInformation("VehicleUpdates: {cnt}", vehicleCount);
                _logger.LogInformation("TripUpdates: {cnt}", tripCount);

                // Record entity metrics
                MetricsService.EntitiesProcessedCounter.Add(feedMessage.Entities.Count, tags);
                if (alertCount > 0)
                    MetricsService.AlertsCounter.Add(alertCount, tags);
                if (vehicleCount > 0)
                    MetricsService.VehicleUpdatesCounter.Add(vehicleCount, tags);
                if (tripCount > 0)
                    MetricsService.TripUpdatesCounter.Add(tripCount, tags);

                NpgsqlConnection dbConnection = await _dataSource.OpenConnectionAsync();
                try
                {
                    var dbStopwatch = Stopwatch.StartNew();

                    //LogThings(feedMessage);

                    await DetectTripUpdate(feed, feedMessage, tags, dbConnection);
                    await DetectVehicleUpdate(feed, feedMessage, tags, dbConnection);
                    await DetectAlertUpdate(feed, feedMessage, tags, dbConnection);

                    dbStopwatch.Stop();
                    MetricsService.DbWriteLatencyMs.Record(dbStopwatch.ElapsedMilliseconds, tags);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process feed");
                }
                finally
                {
                    await dbConnection?.CloseAsync();
                }

                processingStopwatch.Stop();
                MetricsService.FeedProcessingDurationMs.Record(processingStopwatch.ElapsedMilliseconds, tags);
            }
            else
            {
                var tags = MetricsService.CreateFeedTags(feed);
                MetricsService.FeedDownloadFailureCounter.Add(1, tags);
                _logger.LogError("Failed to call target api: {reason} - {msg}", response.StatusCode, response.ReasonPhrase);
            }
        }

        private void LogThings(FeedMessage feedMessage)
        {
            foreach (var item in feedMessage.Entities)
            {
                if (item.TripUpdate != null && item.TripUpdate?.Vehicle != null)
                {
                    _logger.LogInformation("TRIP VehicleDesc: {license} {label}", item.TripUpdate?.Vehicle?.LicensePlate, item.TripUpdate?.Vehicle?.Label);
                }
                if (item.Vehicle != null && item.Vehicle?.Vehicle != null)
                {
                    _logger.LogInformation("VEHICLE VehicleDesc: {license} {label}", item.Vehicle?.Vehicle?.LicensePlate, item.Vehicle?.Vehicle?.Label);
                }
            }
        }

        private async Task DetectAlertUpdate(RealTimeFeed realtimeFeed, FeedMessage feed, KeyValuePair<string, object?>[] tags, NpgsqlConnection dbConnection)
        {
            if (feed.Entities.Any(x => x.Alert != null))
            {
                // Track alerts by effect, cause, and severity
                var alertEffects = feed.Entities
                    .Where(e => e.Alert != null)
                    .GroupBy(e => e.Alert!.Effect)
                    .ToDictionary(g => g.Key, g => g.Count());
                
                var alertCauses = feed.Entities
                    .Where(e => e.Alert != null)
                    .GroupBy(e => e.Alert!.Cause)
                    .ToDictionary(g => g.Key, g => g.Count());
                
                var alertSeverities = feed.Entities
                    .Where(e => e.Alert != null)
                    .GroupBy(e => (e.Alert?.SeverityLevel ?? SeverityLevel.UnknownSeverity))
                    .ToDictionary(g => g.Key, g => g.Count());
                
                foreach (var effect in alertEffects)
                {
                    MetricsService.AlertEffectUpdateCounter(effect.Key, effect.Value, tags);
                }
                
                foreach (var cause in alertCauses)
                {
                    MetricsService.AlertCauseUpdateCounter(cause.Key, cause.Value, tags);
                }
                
                foreach (var severity in alertSeverities)
                {
                    MetricsService.AlertSeverityUpdateCounter(severity.Key, severity.Value, tags);
                }
                
                await ProcessAlertUpdateAsync(realtimeFeed, dbConnection, feed.Entities);
            }
        }

        private async Task DetectTripUpdate(RealTimeFeed realtimeFeed, FeedMessage feed,
            KeyValuePair<string, object?>[] tags, NpgsqlConnection dbConnection)
        {
            var stopTimeScheduleRelationships = feed.Entities
                .Where(e => e.TripUpdate != null)
                .SelectMany(e => e.TripUpdate!.StopTimeUpdate)
                .GroupBy(stu => stu.ScheduleRelationship)
                .ToDictionary(g => g.Key, g => g.Count());

            var scheduleRelationShips = feed.Entities
                .Where(e => e.TripUpdate != null && e.TripUpdate!.Trip != null)
                .Select(e => e.TripUpdate!.Trip)
                .GroupBy(stu => stu.ScheduleRelationship?.ToString() ?? "none")
                .ToDictionary(g => g.Key, g => g.Count());
            
            foreach (var scheduleRelations in scheduleRelationShips)
            {
                MetricsService.TripsScheduleRelationShipUpdateCounter(scheduleRelations.Key, scheduleRelations.Value, tags);
            }
            
            foreach (var scheduleRelations in stopTimeScheduleRelationships)
            {
                MetricsService.TripsStopsScheduleRelationShipUpdateCounter(scheduleRelations.Key, scheduleRelations.Value, tags);
            }
            
            if (feed.Entities.Any(x => x.TripUpdate != null))
            {
                await ProcessTripUpdateAsync(realtimeFeed, dbConnection, feed.Entities);
                foreach (var batch in feed.Entities.Select(x => new Tuple<FeedEntity, List<StopTimeUpdate>?>(x, x.TripUpdate?.StopTimeUpdate)).ToList().ChunkBy(500))
                {
                    await UpdateStopTimeUpdates(realtimeFeed, batch, dbConnection);
                }
            }
        }

        private async Task DetectVehicleUpdate(RealTimeFeed realtimeFeed, FeedMessage feed, KeyValuePair<string, object?>[] tags, NpgsqlConnection dbConnection)
        {
            if (feed.Entities.Any(x => x.Vehicle != null))
            {
                // Track vehicle statuses by type
                var vehicleStatuses = feed.Entities
                    .Where(e => e.Vehicle != null)
                    .GroupBy(e => e.Vehicle!.CurrentStatus)
                    .ToDictionary(g => g.Key, g => g.Count());
                
                var vehicleCongestionLevels = feed.Entities
                    .Where(e => e.Vehicle != null)
                    .GroupBy(e => e.Vehicle!.CongestionLevel ?? CongestionLevel.UnknownCongestionLevel)
                    .ToDictionary(g => g.Key, g => g.Count());
                
                var vehicleOccupancies = feed.Entities
                    .Where(e => e.Vehicle != null)
                    .GroupBy(e => e.Vehicle!.OccupancyStatus ?? OccupancyStatus.NoDataAvailable)
                    .ToDictionary(g => g.Key, g => g.Count());
                
                foreach (var status in vehicleStatuses)
                {
                    MetricsService.VehicleCurrentStatusUpdateCounter(status.Key, status.Value, tags);
                }
                
                foreach (var congestion in vehicleCongestionLevels)
                {
                    MetricsService.VehicleCongestionLevelUpdateCounter(congestion.Key, congestion.Value, tags);
                }
                
                foreach (var occupancy in vehicleOccupancies)
                {
                    MetricsService.VehicleOccupancyStatusUpdateCounter(occupancy.Key, occupancy.Value, tags);
                }
                
                var vehiclePositonsToUpdate = feed.Entities.Where(Entities => Entities.Vehicle != null).Select(Entities => new Tuple<FeedEntity, VehiclePosition>(Entities, Entities.Vehicle)).ToList();
                _logger.LogInformation("Total of {x} updates", vehiclePositonsToUpdate.Count());
                foreach (var batch in vehiclePositonsToUpdate.ChunkBy(500))
                {
                    await ProcessVehiclePositionAsync(realtimeFeed, dbConnection, batch);
                }
            }
        }

        private async Task UpdateStopTimeUpdates(RealTimeFeed feed, IEnumerable<Tuple<FeedEntity, List<StopTimeUpdate>?>> updates, NpgsqlConnection dbConnection)
        {
            _logger.LogInformation("Collecting stop time updates data");
            using var transaction = await dbConnection.BeginTransactionAsync();
            var stopTimeUpdates = new List<PsqlStopTimeUpdate>();

            foreach (var tripBundle in updates)
            {
                if (tripBundle.Item2 != null)
                {
                    var updatesArray = tripBundle.Item2.Select(update => new PsqlStopTimeUpdate()
                    {
                        TripId = tripBundle.Item1.TripUpdate?.Trip.TripId,
                        DataOrigin = feed.SupplierConfigurationName,
                        Id = tripBundle.Item1.Id,
                        LastUpdated = DateTimeOffset.UtcNow,
                        StopSequence = (int?)update.StopSequence,
                        StopId = update.StopId,
                        ArrivalDelay = update.Arrival?.Delay,
                        ArrivalTime = GetTime(update.Arrival?.Time),
                        ArrivalUncertainty = update.Arrival?.Uncertainty,
                        DepartureDelay = update.Departure?.Delay,
                        DepartureTime = GetTime(update.Departure?.Time),
                        DepartureUncertainty = update.Departure?.Uncertainty,
                        ScheduleRelationship = update.ScheduleRelationship.ToString(),
                        StartDate = tripBundle.Item1.TripUpdate?.Trip?.StartDate.ToServiceDate(),
                    }).ToArray();
                    stopTimeUpdates.AddRange(updatesArray);
                }

            }

            _logger.LogInformation("Inserting {amount} updates", stopTimeUpdates.Count);
            // Call the stored procedure once with the DataTable
            var command = new NpgsqlCommand("CALL public.upsert_trip_update_array_stop_time(@updates)", dbConnection)
            {
                CommandType = CommandType.Text,
                Transaction = transaction
            };

            var parameter = command.Parameters.AddWithValue("@updates", stopTimeUpdates);

            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        private static DateTimeOffset? GetTime(long? update)
        {
            if (update.HasValue)
            {
                DateTime origin = new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc);
                origin = origin.AddSeconds(update!.Value);
                return origin;
            }
            return null;
        }

        private async Task ProcessTripUpdateAsync(RealTimeFeed feed, NpgsqlConnection dbConnection, IEnumerable<FeedEntity> tripUpdates)
        {
            _logger.LogInformation("Inserting trip updates");
            using var transaction = await dbConnection.BeginTransactionAsync();
            var updatesArray = tripUpdates.Select(tripUpdate => new PsqlTripUpdate
            {
                Id = tripUpdate.Id,
                TripId = tripUpdate?.TripUpdate?.Trip?.TripId,
                DataOrigin = feed.SupplierConfigurationName,
                InternalId = Guid.NewGuid(),
                LastUpdated = DateTimeOffset.UtcNow,
                Delay = tripUpdate.TripUpdate?.Delay,
                MeasurementTime = tripUpdate.TripUpdate?.Timestamp.ToDateTime(),
                ScheduleRelationShip = tripUpdate.TripUpdate?.Trip?.ScheduleRelationship.ToString(),
                VehicleId = tripUpdate.TripUpdate?.Vehicle?.Id,
                VehicleLabel = tripUpdate.TripUpdate?.Vehicle?.Label,
                VehicleLicensePlate = tripUpdate.TripUpdate?.Vehicle?.LicensePlate,
                VehicleWheelchairAccessible = tripUpdate.TripUpdate?.Vehicle?.WheelchairAccessible.ToString(),
                StartDate = tripUpdate.TripUpdate?.Trip?.StartDate.ToServiceDate()
            }).ToArray();

            var command = new NpgsqlCommand("CALL public.upsert_trip_updates(@updates)", dbConnection)
            {
                CommandType = CommandType.Text,
                Transaction = transaction
            };

            var parameter = command.Parameters.AddWithValue("@updates", updatesArray);

            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Finished inserting trip updates");
        }
        private async Task ProcessAlertUpdateAsync(RealTimeFeed feed, NpgsqlConnection dbConnection, IEnumerable<FeedEntity> alertUpdates)
        {
            _logger.LogInformation("Inserting alert updates");
            var alerts = alertUpdates.ToList();

            // Map FeedEntity to PsqlAlertUpdate
            var updatesArray = alerts.Select(tripUpdate => new PsqlAlertUpdate
            {
                Id = tripUpdate.Id,
                DataOrigin = feed.SupplierConfigurationName,
                InternalId = Guid.NewGuid(),
                LastUpdated = DateTimeOffset.UtcNow,
                Effect = (tripUpdate.Alert?.Effect ?? Effect.UnknownEffect).ToString(),
                Cause = (tripUpdate.Alert?.Cause ?? Cause.UnknownCause).ToString(),
                SeverityLevel = (tripUpdate.Alert?.SeverityLevel ?? SeverityLevel.UnknownSeverity).ToString(),
                Url = tripUpdate.Alert?.Url?.ToString(),
                HeaderText = tripUpdate.Alert?.HeaderText?.Translation?.FirstOrDefault()?.Text?.ToString(),
                DescriptionText = tripUpdate.Alert?.DescriptionText?.Translation?.FirstOrDefault()?.Text?.ToString(),

            }).ToArray();

            // Alerts and their active periods are committed first, in their own transaction.
            //
            // The informed entities used to share this transaction, so one failure there - a
            // deadlock on alert_entities, which happens when the every-minute cleanup deletes
            // rows while this feed inserts them - rolled the whole feed back. The alerts then
            // kept their previous last_updated, the cleanup removed them after five minutes and
            // the next poll re-created them, which is why the change history of a whole feed
            // filled up with created/deleted pairs at once (427 OpenOV alerts twice a day).
            await ExecuteWithDeadlockRetryAsync("alert updates", async () =>
            {
                using var transaction = await dbConnection.BeginTransactionAsync();

                var alertUpdateCommand = new NpgsqlCommand("CALL public.upsert_alert_update(@updates)", dbConnection)
                {
                    CommandType = CommandType.Text,
                    Transaction = transaction
                };

                var alertUpdateParam = alertUpdateCommand.Parameters.AddWithValue("@updates", updatesArray);
                //alertUpdateParam.NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Composite;

                await alertUpdateCommand.ExecuteNonQueryAsync();

                // Insert active periods for each alert
                var activePeriodInserts = new List<PsqlActivePeriod>();
                foreach (var tripUpdate in alerts)
                {
                    if (tripUpdate.Alert?.ActivePeriod?.Count > 0)
                    {
                        foreach (var period in tripUpdate.Alert.ActivePeriod)
                        {
                            activePeriodInserts.Add(new PsqlActivePeriod
                            {
                                id = tripUpdate.Id,
                                data_origin = feed.SupplierConfigurationName,
                                start_time = GetTime((long?)period.Start),
                                end_time = GetTime((long?)period.End)
                            });
                        }
                    }
                }

                // Insert active periods into alert_active_periods table
                if (activePeriodInserts.Any())
                {
                    // Refresh an existing period instead of ignoring it: the cleanup no longer
                    // prunes periods on its own five-minute timer (they now follow the alert row
                    // and cascade with it), so DO NOTHING would freeze the first period we ever
                    // saw. "Ongoing" periods (no end time) carry a rolling start of "now" in some
                    // feeds - keep the original start for those, otherwise every poll would look
                    // like a change.
                    var activePeriodCommand = new NpgsqlCommand(
                        @"INSERT INTO public.alert_active_periods (id, data_origin, start_time, end_time)
                          VALUES (@id, @data_origin, @start_time, @end_time)
                          ON CONFLICT (id, data_origin) DO UPDATE
                          SET start_time = CASE
                                  WHEN alert_active_periods.end_time IS NULL AND EXCLUDED.end_time IS NULL
                                      THEN alert_active_periods.start_time
                                  ELSE EXCLUDED.start_time
                              END,
                              end_time = EXCLUDED.end_time,
                              last_updated = now();",
                        dbConnection)
                    {
                        Transaction = transaction
                    };

                    foreach (var alertPeriod in activePeriodInserts)
                    {
                        activePeriodCommand.Parameters.Clear();
                        activePeriodCommand.Parameters.AddWithValue("@id", alertPeriod.id);
                        activePeriodCommand.Parameters.AddWithValue("@data_origin", alertPeriod.data_origin);
                        activePeriodCommand.Parameters.AddWithValue("@start_time", alertPeriod.start_time.HasValue ? (object)alertPeriod.start_time.Value : DBNull.Value);
                        activePeriodCommand.Parameters.AddWithValue("@end_time", alertPeriod.end_time.HasValue ? (object)alertPeriod.end_time.Value : DBNull.Value);

                        await activePeriodCommand.ExecuteNonQueryAsync();
                    }
                }

                await transaction.CommitAsync();
            });

            // Process informed Entities in a separate unit of work: a failure here can no
            // longer invalidate the alert rows, it only costs the agency/route/trip/stop links
            // until the next poll.
            foreach (var chunk in alerts.FindAll(entity => entity.Alert != null).Chunk(500))
            {
                try
                {
                    await ExecuteWithDeadlockRetryAsync("informed entities", () => InformEntitiesAsync(feed, chunk.ToList(), dbConnection));
                    _logger.LogInformation("Processed new {Entities} alerts", chunk.Length);
                }
                catch (PostgresException ex) when (IsTransientDatabaseError(ex))
                {
                    _logger.LogWarning(
                        "Giving up on informed entities for {Entities} alerts after repeated deadlocks; the alerts themselves are stored and the links are refreshed on the next poll.",
                        chunk.Length);
                }
            }

            _logger.LogInformation("Finished inserting trip updates, active periods, and informed Entities");
        }

        /// <summary>
        /// Deadlocks (40P01) and serialization failures (40001) are expected when several feeds
        /// insert into the realtime tables while the cleanup job deletes from them; they abort
        /// the transaction but the work can simply be retried.
        /// </summary>
        private static bool IsTransientDatabaseError(PostgresException ex)
        {
            return ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure;
        }

        private async Task ExecuteWithDeadlockRetryAsync(string operation, Func<Task> action, int attempts = 3)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await action();
                    return;
                }
                catch (PostgresException ex) when (IsTransientDatabaseError(ex) && attempt < attempts)
                {
                    _logger.LogWarning(ex, "Deadlock during {Operation} (attempt {Attempt}/{Attempts}), retrying", operation, attempt, attempts);
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
                }
            }
        }

        private async Task ProcessVehiclePositionAsync(RealTimeFeed feed, NpgsqlConnection dbConnection, List<Tuple<FeedEntity, VehiclePosition>> vehicleUpdates)
        {
            _logger.LogInformation("Inserting vehicle positions {items}", vehicleUpdates.Count);
            using var transaction = await dbConnection.BeginTransactionAsync();
            var items = new List<PsqlPositionUpdate>();

            // Prepare the array of positions to be inserted
            var positionArray = vehicleUpdates.Select(vehiclePosition =>
            {
                double? latitude = null;
                double? longitude = null;

                if (vehiclePosition.Item2.Position != null)
                {
                    latitude = (double)vehiclePosition.Item2.Position?.Latitude;
                    longitude = (double)vehiclePosition.Item2.Position?.Longitude;
                }

                return new PsqlPositionUpdate
                {
                    id = vehiclePosition.Item1.Id,
                    data_origin = feed.SupplierConfigurationName,
                    last_updated = DateTimeOffset.UtcNow,
                    trip_id = vehiclePosition.Item2.Trip?.TripId,
                    latitude = latitude,
                    longitude = longitude,
                    stop_id = string.IsNullOrWhiteSpace(vehiclePosition.Item2.StopId) ? null : vehiclePosition.Item2.StopId,
                    current_status = vehiclePosition.Item2.CurrentStatus.ToString(),
                    measurement_time = vehiclePosition.Item2.Timestamp.ToDateTime(),
                    congestion_level = vehiclePosition.Item2.CongestionLevel?.ToString() ?? CongestionLevel.UnknownCongestionLevel.ToString(),
                    occupancy_status = vehiclePosition.Item2.OccupancyStatus?.ToString() ?? OccupancyStatus.NoDataAvailable.ToString(),
                    vehicle_id = vehiclePosition.Item2.Vehicle?.Id,
                    vehicle_label = vehiclePosition.Item2.Vehicle?.Label,
                    vehicle_license_plate = vehiclePosition.Item2.Vehicle?.LicensePlate,
                };
            }).ToArray();
            items.AddRange(positionArray);

            // Define the command for batched upsert
            var command = new NpgsqlCommand("CALL public.upsert_position_array(@positions)", dbConnection)
            {
                CommandType = CommandType.Text,
                Transaction = transaction
            };

            // Add array parameter to the command
            var parameter = command.Parameters.AddWithValue("@positions", items.ToArray());
            // Set appropriate NpgsqlDbType if necessary, e.g., NpgsqlDbType.Array

            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();

            _logger.LogInformation("Finished inserting vehicle positions");
        }


        private async Task InformEntitiesAsync(RealTimeFeed feed, List<FeedEntity> feedEntities, NpgsqlConnection dbConnection)
        {
            var tvpRows = new List<PsqlAlertEntity>();

            foreach (var feedMessage in feedEntities)
            {
                if (feedMessage.Alert?.InformedEntity == null)
                    continue;

                foreach (var alertEntity in feedMessage.Alert.InformedEntity)
                {
                    tvpRows.Add(new PsqlAlertEntity
                    {
                        data_origin = feed.SupplierConfigurationName,
                        id = feedMessage.Id,
                        last_updated = DateTimeOffset.UtcNow,
                        agency_id = !string.IsNullOrWhiteSpace(alertEntity.AgencyId) ? alertEntity.AgencyId : null,
                        route_id = !string.IsNullOrWhiteSpace(alertEntity.RouteId) ? alertEntity.RouteId : null,
                        trip_id = alertEntity.Trip?.TripId,
                        stop_id = !string.IsNullOrWhiteSpace(alertEntity.StopId) ? alertEntity.StopId : null
                    });
                }
            }

            if (!tvpRows.Any())
                return;

            await dbConnection.ExecuteAsync(
                "CALL public.upsert_alert_entities(@Entities_input)",
                new { Entities_input = tvpRows.ToArray() },
                commandType: CommandType.Text
            );
        }

        private Guid GetActivePeriod(List<TimeRange> activePeriods)
        {
            return Guid.Empty;
        }

        private static bool LooksLikeNonProtobuf(byte[] content, out string sample)
        {
            sample = string.Empty;
            if (content == null || content.Length == 0)
                return false;

            // Compressed payload (response wasn't decompressed): gzip 1F 8B, zstd 28 B5 2F FD,
            // zlib/deflate 78 xx where (CMF*256+FLG) % 31 == 0
            var isGzip = content.Length >= 2 && content[0] == 0x1F && content[1] == 0x8B;
            var isZstd = content.Length >= 4 && content[0] == 0x28 && content[1] == 0xB5 && content[2] == 0x2F && content[3] == 0xFD;
            var isZlib = content.Length >= 2 && content[0] == 0x78 && (((content[0] << 8) | content[1]) % 31) == 0;
            if (isGzip || isZstd || isZlib)
            {
                var hexLength = (int)System.Math.Min(content.Length, 16);
                sample = "0x" + System.Convert.ToHexString(content, 0, hexLength) + " (compressed payload, not protobuf)";
                return true;
            }

            var length = (int)System.Math.Min(content.Length, 512);
            sample = System.Text.Encoding.UTF8.GetString(content, 0, length);
            var trimmed = sample.TrimStart();
            if (trimmed.StartsWith("{") || trimmed.StartsWith("[") || trimmed.StartsWith("<") || sample.IndexOf("html", System.StringComparison.OrdinalIgnoreCase) >= 0 || sample.IndexOf("json", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Hangfire;
using Microsoft.Extensions.Logging;
using Relisten.Api.Models;
using Relisten.Api.Models.Api;
using Relisten.Data;

namespace Relisten.Services.Popularity
{
    public enum PopularitySortWindow
    {
        Hours48,
        Days7,
        Days30,
    }

    public partial class PopularityService
    {
        private const string LegacyListPrefix = "popularity:legacy:v2:";
        private static readonly TimeSpan LegacyListExpiry = TimeSpan.FromHours(2);

        internal const int DefaultStaleAfterSeconds = 60 * 60;
        internal const int ArtistTrendingPlays48hFloor = 130;
        internal const int ArtistTrendingPlays30dFloor = 1808;
        internal const int ShowTrendingPlays48hFloor = 9;
        internal const int ShowTrendingPlays30dFloor = 7;
        internal const int YearTrendingPlays48hFloor = 12;
        internal const int YearTrendingPlays30dFloor = 67;

        private readonly DbService db;
        private readonly PopularityStore store;
        private readonly PopularityCacheService cache;
        private readonly IBackgroundJobClient backgroundJobs;
        private readonly ILogger<PopularityService> logger;

        public PopularityService(
            DbService db,
            PopularityCacheService cache,
            IBackgroundJobClient backgroundJobs,
            ILogger<PopularityService> logger
        )
        {
            this.db = db;
            store = new PopularityStore(db);
            this.cache = cache;
            this.backgroundJobs = backgroundJobs;
            this.logger = logger;
        }

        public async Task<Dictionary<Guid, PopularityMetrics>> GetArtistPopularityMap(
            bool allowStale = true
        )
        {
            var key = "popularity:artists:map:30d-48h";
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                ComputeArtistPopularityMap,
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job => job.RefreshArtistPopularityMap()),
                allowStale
            );
        }

        public async Task<Dictionary<Guid, PopularityMetrics>> GetShowPopularityMapForArtist(
            Guid artistUuid,
            bool allowStale = true
        )
        {
            var cached = await GetShowPopularityCacheMapForArtist(artistUuid, allowStale);
            return cached.ToDictionary(
                entry => entry.Key,
                entry => CachedShowPopularityMapper.ToPopularityMetrics(entry.Value)
            );
        }

        public async Task<Dictionary<Guid, PopularityMetrics>> GetYearPopularityMapForArtist(
            Guid artistUuid,
            bool allowStale = true
        )
        {
            var key = $"popularity:artist:{artistUuid}:years:map:30d-48h";
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputeYearPopularityMapForArtist(artistUuid),
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job =>
                        job.RefreshYearPopularityMapForArtist(artistUuid)
                    ),
                allowStale
            );
        }

        public async Task<IReadOnlyList<PopularArtistListItem>> GetPopularArtists(
            int limit,
            bool allowStale = true
        )
        {
            var key = $"{LegacyListPrefix}artists:hot:30d:{limit}";
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputePopularArtists(limit),
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job => job.RefreshPopularArtists(limit)),
                allowStale,
                expiry: LegacyListExpiry
            );
        }

        public async Task<IReadOnlyList<PopularArtistListItem>> GetTrendingArtists(
            int limit,
            bool allowStale = true
        )
        {
            var key = $"{LegacyListPrefix}artists:trending:48h:{limit}";
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputeTrendingArtists(limit),
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job =>
                        job.RefreshTrendingArtists(limit)
                    ),
                allowStale,
                expiry: LegacyListExpiry
            );
        }

        public async Task<IReadOnlyList<Show>> GetPopularShows(
            int limit,
            bool allowStale = true,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var key = GetShowPopularityCacheKey("shows:hot:30d", limit, sortWindow);
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputePopularShows(limit, sortWindow),
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job =>
                        job.RefreshPopularShows(limit, sortWindow)
                    ),
                allowStale,
                expiry: LegacyListExpiry
            );
        }

        public async Task<IReadOnlyList<Show>> GetTrendingShows(
            int limit,
            bool allowStale = true,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var key = GetShowPopularityCacheKey("shows:trending:48h", limit, sortWindow);
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputeTrendingShows(limit, sortWindow),
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job =>
                        job.RefreshTrendingShows(limit, sortWindow)
                    ),
                allowStale,
                expiry: LegacyListExpiry
            );
        }

        public async Task<ArtistPopularTrendingShowsResponse> GetArtistPopularTrendingShows(
            Artist artist,
            int limit,
            bool allowStale = true,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var candidateShows = await BuildArtistShowCandidates(artist, allowStale);
            return CreateArtistPopularTrendingShowsResponse(
                artist,
                candidateShows,
                limit,
                sortWindow
            );
        }

        public async Task<MultiArtistPopularTrendingShowsResponse> GetArtistsPopularTrendingShows(
            IReadOnlyList<Artist>? artists,
            int limit,
            bool allowStale = true,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            if (artists == null || artists.Count == 0)
            {
                return new MultiArtistPopularTrendingShowsResponse();
            }

            var artistResults = await Task.WhenAll(
                artists.Select(artist =>
                    GetArtistPopularTrendingShows(artist, limit, allowStale, sortWindow)
                )
            );

            return new MultiArtistPopularTrendingShowsResponse { artists = artistResults.ToList() };
        }

        public async Task<IReadOnlyList<Show>> GetArtistsMomentumShows(
            IReadOnlyList<Artist>? artists,
            int limit,
            bool allowStale = true
        )
        {
            if (artists == null || artists.Count == 0)
            {
                return [];
            }

            var mapsByArtist = await Task.WhenAll(
                artists.Select(async artist => new
                {
                    artist,
                    map = await GetShowPopularityCacheMapForArtist(artist.uuid, allowStale),
                })
            );

            var candidates = mapsByArtist
                .SelectMany(item =>
                    item.map.Select(entry => new
                    {
                        item.artist,
                        showUuid = entry.Key,
                        cached = entry.Value,
                    })
                )
                .ToList();

            if (candidates.Count == 0)
            {
                return [];
            }

            var topCandidates = candidates
                .Select(item =>
                {
                    var rankingMomentum = CachedShowPopularityMapper.GetRankingMomentumScore(
                        item.cached
                    );
                    var rawMomentum = CachedShowPopularityMapper.GetRawMomentumScore(item.cached);

                    return new
                    {
                        item.artist,
                        item.showUuid,
                        item.cached,
                        rankingMomentum,
                        rawMomentum,
                    };
                })
                .OrderByDescending(item => item.rankingMomentum)
                .ThenByDescending(item => item.rawMomentum)
                .ThenByDescending(item => item.cached.windows.days_30d.hot_score)
                .ThenByDescending(item => item.cached.windows.days_30d.plays)
                .Take(limit)
                .ToList();

            var featuresByArtistUuid = artists
                .GroupBy(artist => artist.uuid)
                .ToDictionary(group => group.Key, group => group.First().features);

            var showDetailsByUuid = await LoadShowDetailsByUuid(
                topCandidates.Select(item => item.showUuid),
                featuresByArtistUuid
            );

            if (showDetailsByUuid.Count == 0)
            {
                return [];
            }

            var ordered = new List<Show>(topCandidates.Count);
            foreach (var candidate in topCandidates)
            {
                if (!showDetailsByUuid.TryGetValue(candidate.showUuid, out var show))
                {
                    continue;
                }

                var metrics = CachedShowPopularityMapper.ToPopularityMetrics(candidate.cached);
                metrics.momentum_score = candidate.rankingMomentum;
                show.popularity = metrics;
                ordered.Add(show);
            }

            return ordered;
        }

        public async Task<IReadOnlyList<PopularYearListItem>> GetPopularYears(
            int limit,
            bool allowStale = true
        )
        {
            var key = $"{LegacyListPrefix}years:hot:30d:{limit}";
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputePopularYears(limit),
                () => backgroundJobs.Enqueue<PopularityJobs>(job => job.RefreshPopularYears(limit)),
                allowStale,
                expiry: LegacyListExpiry
            );
        }

        public async Task<IReadOnlyList<PopularYearListItem>> GetTrendingYears(
            int limit,
            bool allowStale = true
        )
        {
            var key = $"{LegacyListPrefix}years:trending:48h:{limit}";
            return await GetOrRefresh(
                key,
                DefaultStaleAfterSeconds,
                () => ComputeTrendingYears(limit),
                () =>
                    backgroundJobs.Enqueue<PopularityJobs>(job => job.RefreshTrendingYears(limit)),
                allowStale,
                expiry: LegacyListExpiry
            );
        }

        public Task RefreshArtistPopularityMap() => PublishArtistPopularity();

        private async Task<Dictionary<Guid, PopularityMetrics>> PublishArtistPopularity()
        {
            var map = await ComputeArtistPopularityMap();
            await cache.SetAsync("popularity:artists:map:30d-48h", NewCacheEntry(map));
            return map;
        }

        public async Task RefreshShowPopularityMapForArtist(Guid artistUuid)
        {
            var map = await ComputeShowPopularityMapForArtist(artistUuid);
            await cache.SetAsync(
                $"popularity:artist:{artistUuid}:shows:map:30d-48h",
                NewCacheEntry(map)
            );
        }

        public async Task RefreshYearPopularityMapForArtist(Guid artistUuid)
        {
            var map = await ComputeYearPopularityMapForArtist(artistUuid);
            await cache.SetAsync(
                $"popularity:artist:{artistUuid}:years:map:30d-48h",
                NewCacheEntry(map)
            );
        }

        public async Task RefreshPopularArtists(int limit)
        {
            var list = await ComputePopularArtists(limit);
            await cache.SetAsync(
                $"{LegacyListPrefix}artists:hot:30d:{limit}",
                NewCacheEntry(list),
                expiry: LegacyListExpiry
            );
        }

        public async Task RefreshTrendingArtists(int limit)
        {
            var list = await ComputeTrendingArtists(limit);
            await cache.SetAsync(
                $"{LegacyListPrefix}artists:trending:48h:{limit}",
                NewCacheEntry(list),
                expiry: LegacyListExpiry
            );
        }

        public async Task RefreshPopularShows(
            int limit,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var list = await ComputePopularShows(limit, sortWindow);
            await cache.SetAsync(
                GetShowPopularityCacheKey("shows:hot:30d", limit, sortWindow),
                NewCacheEntry(list),
                expiry: LegacyListExpiry
            );
        }

        public async Task RefreshTrendingShows(
            int limit,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var list = await ComputeTrendingShows(limit, sortWindow);
            await cache.SetAsync(
                GetShowPopularityCacheKey("shows:trending:48h", limit, sortWindow),
                NewCacheEntry(list),
                expiry: LegacyListExpiry
            );
        }

        public async Task RefreshPopularYears(int limit)
        {
            var list = await ComputePopularYears(limit);
            await cache.SetAsync(
                $"{LegacyListPrefix}years:hot:30d:{limit}",
                NewCacheEntry(list),
                expiry: LegacyListExpiry
            );
        }

        public async Task RefreshTrendingYears(int limit)
        {
            var list = await ComputeTrendingYears(limit);
            await cache.SetAsync(
                $"{LegacyListPrefix}years:trending:48h:{limit}",
                NewCacheEntry(list),
                expiry: LegacyListExpiry
            );
        }

        public void ApplyArtistPopularity(
            IEnumerable<ArtistWithCounts> artists,
            Dictionary<Guid, PopularityMetrics> map
        )
        {
            foreach (var artist in artists)
            {
                if (map.TryGetValue(artist.uuid, out var metrics))
                {
                    artist.popularity = metrics;
                }
            }
        }

        public void ApplyYearPopularity(
            IEnumerable<Year> years,
            Dictionary<Guid, PopularityMetrics> map
        )
        {
            foreach (var year in years)
            {
                if (map.TryGetValue(year.uuid, out var metrics))
                {
                    year.popularity = metrics;
                }
            }
        }

        public void ApplyShowPopularity(
            IEnumerable<Show> shows,
            Dictionary<Guid, PopularityMetrics> map
        )
        {
            foreach (var show in shows)
            {
                if (map.TryGetValue(show.uuid, out var metrics))
                {
                    show.popularity = metrics;
                }
            }
        }

        private async Task<
            Dictionary<Guid, CachedShowPopularity>
        > GetShowPopularityCacheMapForArtist(Guid artistUuid, bool allowStale = true)
        {
            var key = $"popularity:artist:{artistUuid}:shows:map:30d-48h";
            var cached = await TryGetShowPopularityCacheMap(key);
            if (cached.HasValue && cached.Entry != null)
            {
                if (!cached.IsStale)
                {
                    return cached.Entry.data;
                }

                if (allowStale)
                {
                    backgroundJobs.Enqueue<PopularityJobs>(job =>
                        job.RefreshShowPopularityMapForArtist(artistUuid)
                    );
                    return cached.Entry.data;
                }
            }

            var fresh = await ComputeShowPopularityMapForArtist(artistUuid);
            await cache.SetAsync(key, NewCacheEntry(fresh));
            return fresh;
        }

        private async Task<
            PopularityCacheResult<Dictionary<Guid, CachedShowPopularity>>
        > TryGetShowPopularityCacheMap(string key)
        {
            try
            {
                var cached = await cache.GetAsync<Dictionary<Guid, CachedShowPopularity>>(key);
                if (cached.HasValue && cached.Entry != null)
                {
                    cached.Entry.data = CachedShowPopularityMapper.NormalizeCachedShowPopularityMap(
                        cached.Entry.data
                    );
                }

                if (cached.HasValue)
                {
                    return cached;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to deserialize cached show popularity map using cache DTO. Falling back to legacy DTO."
                );
            }

            try
            {
                var legacy = await cache.GetAsync<Dictionary<Guid, PopularityMetrics>>(key);
                if (!legacy.HasValue || legacy.Entry == null)
                {
                    return new PopularityCacheResult<Dictionary<Guid, CachedShowPopularity>>
                    {
                        HasValue = false,
                    };
                }

                return new PopularityCacheResult<Dictionary<Guid, CachedShowPopularity>>
                {
                    HasValue = true,
                    IsStale = legacy.IsStale,
                    Entry = new PopularityCacheEntry<Dictionary<Guid, CachedShowPopularity>>
                    {
                        generated_at = legacy.Entry.generated_at,
                        stale_after_seconds = legacy.Entry.stale_after_seconds,
                        data = CachedShowPopularityMapper.ConvertLegacyShowPopularityMap(
                            legacy.Entry.data ?? new Dictionary<Guid, PopularityMetrics>()
                        ),
                    },
                };
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to deserialize legacy cached show popularity map.");
                return new PopularityCacheResult<Dictionary<Guid, CachedShowPopularity>>
                {
                    HasValue = false,
                };
            }
        }

        private async Task<T> GetOrRefresh<T>(
            string key,
            int staleAfterSeconds,
            Func<Task<T>> factory,
            Action refreshAction,
            bool allowStale,
            TimeSpan? expiry = null
        )
        {
            var cached = await cache.GetAsync<T>(key);
            if (cached.HasValue && cached.Entry != null)
            {
                if (!cached.IsStale)
                {
                    return cached.Entry.data;
                }

                if (allowStale)
                {
                    refreshAction();
                    return cached.Entry.data;
                }
            }

            var fresh = await factory();
            await cache.SetAsync(key, NewCacheEntry(fresh, staleAfterSeconds), expiry);
            return fresh;
        }

        private PopularityCacheEntry<T> NewCacheEntry<T>(
            T data,
            int staleAfterSeconds = DefaultStaleAfterSeconds
        )
        {
            return new PopularityCacheEntry<T>
            {
                data = data,
                generated_at = DateTime.UtcNow,
                stale_after_seconds = staleAfterSeconds,
            };
        }

        private async Task<Dictionary<Guid, PopularityMetrics>> ComputeArtistPopularityMap()
        {
            var generatedAt = DateTime.UtcNow;
            var rows = await db.WithConnection(con =>
                con.QueryAsync<PopularityRow>(
                    @"
                WITH plays_90d AS (
                    SELECT artist_uuid, SUM(plays) AS plays_90d
                    FROM source_track_plays_daily
                    WHERE play_day >= now() - interval '90 days'
                    GROUP BY 1
                ),
                plays_30d AS (
                    SELECT artist_uuid, SUM(plays) AS plays_30d,
                        SUM(total_track_seconds)::bigint AS seconds_30d
                    FROM source_track_plays_daily
                    WHERE play_day >= now() - interval '30 days'
                    GROUP BY 1
                ),
                plays_7d AS (
                    SELECT artist_uuid, SUM(plays) AS plays_7d,
                        SUM(total_track_seconds)::bigint AS seconds_7d
                    FROM source_track_plays_daily
                    WHERE play_day >= now() - interval '7 days'
                    GROUP BY 1
                ),
                plays_6h AS (
                    SELECT artist_uuid, SUM(plays) AS plays_6h
                    FROM source_track_plays_hourly
                    WHERE play_hour >= now() - interval '6 hours'
                    GROUP BY 1
                ),
                plays_48h AS (
                    SELECT artist_uuid, SUM(plays) AS plays_48h,
                        SUM(total_track_seconds)::bigint AS seconds_48h
                    FROM source_track_plays_hourly
                    WHERE play_hour >= now() - interval '48 hours'
                    GROUP BY 1
                )
                SELECT
                    COALESCE(p30.artist_uuid, p48.artist_uuid, p7.artist_uuid, p90.artist_uuid, p6.artist_uuid) AS uuid,
                    COALESCE(p30.plays_30d, 0) AS plays_30d,
                    COALESCE(p7.plays_7d, 0) AS plays_7d,
                    COALESCE(p48.plays_48h, 0) AS plays_48h
                    , COALESCE(p90.plays_90d, 0) AS plays_90d
                    , COALESCE(p6.plays_6h, 0) AS plays_6h
                    , COALESCE(p30.seconds_30d, 0) AS seconds_30d
                    , COALESCE(p7.seconds_7d, 0) AS seconds_7d
                    , COALESCE(p48.seconds_48h, 0) AS seconds_48h
                FROM plays_30d p30
                FULL OUTER JOIN plays_48h p48 ON p48.artist_uuid = p30.artist_uuid
                FULL OUTER JOIN plays_7d p7 ON p7.artist_uuid = COALESCE(p30.artist_uuid, p48.artist_uuid)
                FULL OUTER JOIN plays_90d p90 ON p90.artist_uuid = COALESCE(p30.artist_uuid, p48.artist_uuid, p7.artist_uuid)
                FULL OUTER JOIN plays_6h p6 ON p6.artist_uuid = COALESCE(p30.artist_uuid, p48.artist_uuid, p7.artist_uuid, p90.artist_uuid)
            "
                )
            );

            var map = BuildMetricsMap(rows);
            await store.ReplaceArtists(map, generatedAt);
            return map;
        }

        private async Task<
            Dictionary<Guid, CachedShowPopularity>
        > ComputeShowPopularityMapForArtist(Guid artistUuid)
        {
            var generatedAt = DateTime.UtcNow;
            var rows = await db.WithConnection(con =>
                con.QueryAsync<PopularityShowCacheRow>(
                    @"
                WITH artist_ref AS (
                    SELECT id
                    FROM artists
                    WHERE uuid = @artistUuid
                ),
                artist_show_dates AS (
                    SELECT
                        s.uuid,
                        s.date::date AS show_date
                    FROM shows s
                    JOIN artist_ref ar ON ar.id = s.artist_id
                ),
                plays_90d AS (
                    SELECT show_uuid AS uuid, SUM(plays) AS plays_90d
                    FROM source_track_plays_daily
                    WHERE artist_uuid = @artistUuid
                      AND play_day >= now() - interval '90 days'
                    GROUP BY 1
                ),
                plays_30d AS (
                    SELECT show_uuid AS uuid, SUM(plays) AS plays_30d,
                        SUM(total_track_seconds)::bigint AS seconds_30d
                    FROM source_track_plays_daily
                    WHERE artist_uuid = @artistUuid
                      AND play_day >= now() - interval '30 days'
                    GROUP BY 1
                ),
                plays_7d_raw AS MATERIALIZED (
                    SELECT
                        p.show_uuid AS uuid,
                        p.plays,
                        p.total_track_seconds,
                        p.play_day::date AS play_day
                    FROM source_track_plays_daily p
                    WHERE p.artist_uuid = @artistUuid
                      AND p.play_day >= now() - interval '7 days'
                ),
                plays_7d AS (
                    SELECT
                        uuid,
                        SUM(plays) AS plays_7d,
                        SUM(total_track_seconds)::bigint AS seconds_7d
                    FROM plays_7d_raw
                    GROUP BY 1
                ),
                plays_6h AS (
                    SELECT show_uuid AS uuid, SUM(plays) AS plays_6h
                    FROM source_track_plays_hourly
                    WHERE artist_uuid = @artistUuid
                      AND play_hour >= now() - interval '6 hours'
                    GROUP BY 1
                ),
                plays_48h AS (
                    SELECT show_uuid AS uuid, SUM(plays) AS plays_48h,
                        SUM(total_track_seconds)::bigint AS seconds_48h
                    FROM source_track_plays_hourly
                    WHERE artist_uuid = @artistUuid
                      AND play_hour >= now() - interval '48 hours'
                    GROUP BY 1
                ),
                otd_candidates_7d AS (
                    SELECT
                        p.uuid,
                        p.plays,
                        p.play_day,
                        s.show_date,
                        make_date(
                            EXTRACT(YEAR FROM p.play_day)::int,
                            EXTRACT(MONTH FROM s.show_date)::int,
                            LEAST(
                                EXTRACT(DAY FROM s.show_date)::int,
                                EXTRACT(DAY FROM (
                                    date_trunc('month',
                                        make_date(
                                            EXTRACT(YEAR FROM p.play_day)::int,
                                            EXTRACT(MONTH FROM s.show_date)::int,
                                            1
                                        ) + interval '1 month'
                                    ) - interval '1 day'
                                ))::int
                            )
                        ) AS anniversary_date
                    FROM plays_7d_raw p
                    JOIN artist_show_dates s ON s.uuid = p.uuid
                ),
                otd_penalty_7d AS (
                    SELECT
                        uuid,
                        SUM(
                            CASE
                                WHEN EXTRACT(YEAR FROM play_day)::int > EXTRACT(YEAR FROM show_date)::int
                                     AND (play_day - anniversary_date) BETWEEN 0 AND @otdPenaltyWindowDays
                                THEN plays * exp(
                                    -ln(2.0) * (
                                        (play_day - anniversary_date)::double precision / @otdPenaltyHalfLifeDays
                                    )
                                )
                                ELSE 0
                            END
                        ) AS weighted_penalized_plays_7d
                    FROM otd_candidates_7d
                    GROUP BY 1
                )
                SELECT
                    COALESCE(p30.uuid, p48.uuid, p7.uuid, p90.uuid, p6.uuid) AS uuid,
                    COALESCE(p30.plays_30d, 0) AS plays_30d,
                    COALESCE(p7.plays_7d, 0) AS plays_7d,
                    COALESCE(p48.plays_48h, 0) AS plays_48h
                    , COALESCE(p90.plays_90d, 0) AS plays_90d
                    , COALESCE(p6.plays_6h, 0) AS plays_6h
                    , COALESCE(p30.seconds_30d, 0) AS seconds_30d
                    , COALESCE(p7.seconds_7d, 0) AS seconds_7d
                    , COALESCE(p48.seconds_48h, 0) AS seconds_48h
                    , COALESCE(otd.weighted_penalized_plays_7d, 0)::double precision AS weighted_penalized_plays_7d
                FROM plays_30d p30
                FULL OUTER JOIN plays_48h p48 ON p48.uuid = p30.uuid
                FULL OUTER JOIN plays_7d p7 ON p7.uuid = COALESCE(p30.uuid, p48.uuid)
                FULL OUTER JOIN plays_90d p90 ON p90.uuid = COALESCE(p30.uuid, p48.uuid, p7.uuid)
                FULL OUTER JOIN plays_6h p6 ON p6.uuid = COALESCE(p30.uuid, p48.uuid, p7.uuid, p90.uuid)
                LEFT JOIN otd_penalty_7d otd ON otd.uuid = COALESCE(p30.uuid, p48.uuid, p7.uuid, p90.uuid, p6.uuid)
            ",
                    new
                    {
                        artistUuid,
                        otdPenaltyWindowDays = ShowMomentumScoring.HistoricalPenaltyWindowDays,
                        otdPenaltyHalfLifeDays = ShowMomentumScoring.HistoricalPenaltyHalfLifeDays,
                    }
                )
            );

            var map = BuildShowPopularityCacheMap(rows);
            await store.ReplaceArtistShows(artistUuid, map, generatedAt);
            return map;
        }

        private async Task<Dictionary<Guid, PopularityMetrics>> ComputeYearPopularityMapForArtist(
            Guid artistUuid
        )
        {
            var generatedAt = DateTime.UtcNow;
            var rows = await db.WithConnection(con =>
                con.QueryAsync<PopularityRow>(
                    @"
                WITH daily AS (
                    SELECT
                        y.uuid,
                        SUM(p.plays) AS plays_90d,
                        SUM(p.plays) FILTER (
                            WHERE p.play_day >= now() - interval '30 days'
                        ) AS plays_30d,
                        SUM(p.plays) FILTER (
                            WHERE p.play_day >= now() - interval '7 days'
                        ) AS plays_7d,
                        SUM(p.total_track_seconds) FILTER (
                            WHERE p.play_day >= now() - interval '30 days'
                        )::bigint AS seconds_30d,
                        SUM(p.total_track_seconds) FILTER (
                            WHERE p.play_day >= now() - interval '7 days'
                        )::bigint AS seconds_7d
                    FROM source_track_plays_daily p
                    JOIN shows s ON s.uuid = p.show_uuid
                    JOIN years y ON y.id = s.year_id
                    WHERE p.artist_uuid = @artistUuid
                      AND p.play_day >= now() - interval '90 days'
                    GROUP BY 1
                ),
                hourly AS (
                    SELECT
                        y.uuid,
                        SUM(p.plays) AS plays_48h,
                        SUM(p.plays) FILTER (
                            WHERE p.play_hour >= now() - interval '6 hours'
                        ) AS plays_6h,
                        SUM(p.total_track_seconds)::bigint AS seconds_48h
                    FROM source_track_plays_hourly p
                    JOIN shows s ON s.uuid = p.show_uuid
                    JOIN years y ON y.id = s.year_id
                    WHERE p.artist_uuid = @artistUuid
                      AND p.play_hour >= now() - interval '48 hours'
                    GROUP BY 1
                )
                SELECT
                    COALESCE(d.uuid, h.uuid) AS uuid,
                    COALESCE(d.plays_30d, 0) AS plays_30d,
                    COALESCE(d.plays_7d, 0) AS plays_7d,
                    COALESCE(h.plays_48h, 0) AS plays_48h,
                    COALESCE(d.plays_90d, 0) AS plays_90d,
                    COALESCE(h.plays_6h, 0) AS plays_6h,
                    COALESCE(d.seconds_30d, 0) AS seconds_30d,
                    COALESCE(d.seconds_7d, 0) AS seconds_7d,
                    COALESCE(h.seconds_48h, 0) AS seconds_48h
                FROM daily d
                FULL OUTER JOIN hourly h ON h.uuid = d.uuid
            ",
                    new { artistUuid }
                )
            );

            var map = BuildMetricsMap(rows);
            await store.ReplaceYears(artistUuid, map, generatedAt);
            return map;
        }

        // Legacy artist lists normalize only 30-day-active artists. The metric
        // map spans 90 days; keep this calculation to preserve legacy scores.
        private async Task<IReadOnlyList<PopularArtistListItem>> ComputePopularArtists(int limit)
        {
            var rows = await db.WithConnection(con =>
                con.QueryAsync<PopularityArtistRow>(
                    $@"
                WITH plays_90d AS (
                    SELECT artist_uuid, SUM(plays) AS plays_90d
                    FROM source_track_plays_daily
                    WHERE play_day >= now() - interval '90 days'
                    GROUP BY 1
                ),
                plays_30d AS (
                    SELECT artist_uuid, SUM(plays) AS plays_30d,
                        SUM(total_track_seconds)::bigint AS seconds_30d
                    FROM source_track_plays_daily
                    WHERE play_day >= now() - interval '30 days'
                    GROUP BY 1
                ),
                plays_7d AS (
                    SELECT artist_uuid, SUM(plays) AS plays_7d,
                        SUM(total_track_seconds)::bigint AS seconds_7d
                    FROM source_track_plays_daily
                    WHERE play_day >= now() - interval '7 days'
                    GROUP BY 1
                ),
                plays_6h AS (
                    SELECT artist_uuid, SUM(plays) AS plays_6h
                    FROM source_track_plays_hourly
                    WHERE play_hour >= now() - interval '6 hours'
                    GROUP BY 1
                ),
                plays_48h AS (
                    SELECT artist_uuid, SUM(plays) AS plays_48h,
                        SUM(total_track_seconds)::bigint AS seconds_48h
                    FROM source_track_plays_hourly
                    WHERE play_hour >= now() - interval '48 hours'
                    GROUP BY 1
                )
                SELECT
                    a.uuid AS artist_uuid,
                    a.name,
                    COALESCE(p30.plays_30d, 0) AS plays_30d,
                    COALESCE(p7.plays_7d, 0) AS plays_7d,
                    COALESCE(p48.plays_48h, 0) AS plays_48h
                    , COALESCE(p90.plays_90d, 0) AS plays_90d
                    , COALESCE(p6.plays_6h, 0) AS plays_6h
                    , COALESCE(p30.seconds_30d, 0) AS seconds_30d
                    , COALESCE(p7.seconds_7d, 0) AS seconds_7d
                    , COALESCE(p48.seconds_48h, 0) AS seconds_48h
                FROM artists a
                LEFT JOIN plays_30d p30 ON p30.artist_uuid = a.uuid
                LEFT JOIN plays_7d p7 ON p7.artist_uuid = a.uuid
                LEFT JOIN plays_48h p48 ON p48.artist_uuid = a.uuid
                LEFT JOIN plays_90d p90 ON p90.artist_uuid = a.uuid
                LEFT JOIN plays_6h p6 ON p6.artist_uuid = a.uuid
                WHERE p30.plays_30d IS NOT NULL AND {LegacyArtistScope.Predicate}
            "
                )
            );

            var items = rows.Select(row => new PopularArtistListItem
                {
                    artist_uuid = row.artist_uuid,
                    name = row.name,
                    plays_30d = row.plays_30d,
                    plays_48h = row.plays_48h,
                    trend_ratio = ComputeTrendRatio(row.plays_48h, row.plays_90d),
                    popularity = CreateMetrics(
                        row.plays_30d,
                        row.plays_7d,
                        row.plays_6h,
                        row.plays_48h,
                        row.plays_90d,
                        row.seconds_30d,
                        row.seconds_7d,
                        row.seconds_48h
                    ),
                })
                .ToList();

            ApplyMomentumScores(items.Select(item => item.popularity).ToList());

            var ordered = items
                .OrderByDescending(item => item.popularity.windows.days_30d.hot_score)
                .ThenByDescending(item => item.plays_30d)
                .Take(limit)
                .ToList();

            AssignRanks(ordered);
            return ordered;
        }

        private async Task<IReadOnlyList<PopularArtistListItem>> ComputeTrendingArtists(int limit)
        {
            var items = await ComputePopularArtists(int.MaxValue);
            var filtered = items
                .Where(item =>
                    item.plays_48h >= ArtistTrendingPlays48hFloor
                    && item.plays_30d >= ArtistTrendingPlays30dFloor
                )
                .OrderByDescending(item => item.trend_ratio)
                .ThenByDescending(item => item.popularity.windows.days_30d.hot_score)
                .Take(limit)
                .ToList();

            AssignRanks(filtered);
            return filtered;
        }

        private async Task<IReadOnlyList<Show>> ComputePopularShows(
            int limit,
            PopularitySortWindow sortWindow
        )
        {
            var map = await ComputeGlobalShowPopularityMap(legacyArtistsOnly: true);
            var details = await LoadShowDetailsByUuid(map.Keys, null);
            foreach (var show in details.Values)
            {
                show.popularity = map[show.uuid];
            }
            return RankPopularArtistShows(details.Values.ToArray(), limit, sortWindow);
        }

        private async Task<IReadOnlyList<Show>> ComputeTrendingShows(
            int limit,
            PopularitySortWindow sortWindow
        )
        {
            var items = await ComputePopularShows(int.MaxValue, sortWindow);
            var filtered = items
                .Where(item =>
                    (item.popularity?.windows.hours_48h.plays ?? 0) >= ShowTrendingPlays48hFloor
                    && (item.popularity?.windows.days_30d.plays ?? 0) >= ShowTrendingPlays30dFloor
                )
                .OrderByDescending(item => GetSortWindowHotScore(item, sortWindow))
                .ThenByDescending(item => GetSortWindowPlays(item, sortWindow))
                .ThenByDescending(item => item.popularity?.trend_ratio ?? 0)
                .Take(limit)
                .ToList();

            return filtered;
        }

        private async Task<IReadOnlyList<Show>> BuildArtistShowCandidates(
            Artist artist,
            bool allowStale
        )
        {
            var showPopularity = await GetShowPopularityMapForArtist(artist.uuid, allowStale);
            if (showPopularity.Count == 0)
            {
                return [];
            }

            IReadOnlyDictionary<Guid, Features>? featuresByArtistUuid =
                artist.features == null
                    ? null
                    : new Dictionary<Guid, Features> { [artist.uuid] = artist.features };

            var showDetails = await LoadShowDetailsByUuid(
                showPopularity.Keys,
                featuresByArtistUuid
            );
            if (showDetails.Count == 0)
            {
                return [];
            }

            var items = new List<Show>(showDetails.Count);
            foreach (var show in showDetails.Values)
            {
                if (!showPopularity.TryGetValue(show.uuid, out var metrics))
                {
                    continue;
                }

                show.popularity = metrics;
                items.Add(show);
            }

            return items;
        }

        internal static ArtistPopularTrendingShowsResponse CreateArtistPopularTrendingShowsResponse(
            Artist artist,
            IReadOnlyList<Show> candidateShows,
            int limit,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            return new ArtistPopularTrendingShowsResponse
            {
                artist_uuid = artist.uuid,
                artist_name = artist.name,
                popular_shows = RankPopularArtistShows(candidateShows, limit, sortWindow),
                trending_shows = RankTrendingArtistShows(candidateShows, limit, sortWindow),
            };
        }

        internal static IReadOnlyList<Show> RankPopularArtistShows(
            IReadOnlyList<Show> candidateShows,
            int limit,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var ordered = candidateShows
                .OrderByDescending(item => GetSortWindowHotScore(item, sortWindow))
                .ThenByDescending(item => GetSortWindowPlays(item, sortWindow))
                .Take(limit)
                .ToList();

            return ordered;
        }

        internal static IReadOnlyList<Show> RankTrendingArtistShows(
            IReadOnlyList<Show> candidateShows,
            int limit,
            PopularitySortWindow sortWindow = PopularitySortWindow.Days30
        )
        {
            var filtered = candidateShows
                .Where(item =>
                    (item.popularity?.windows.hours_48h.plays ?? 0) >= ShowTrendingPlays48hFloor
                    && (item.popularity?.windows.days_30d.plays ?? 0) >= ShowTrendingPlays30dFloor
                )
                .OrderByDescending(item => GetSortWindowHotScore(item, sortWindow))
                .ThenByDescending(item => GetSortWindowPlays(item, sortWindow))
                .ThenByDescending(item => item.popularity?.trend_ratio ?? 0)
                .Take(limit)
                .ToList();

            return filtered;
        }

        private static double GetSortWindowHotScore(Show show, PopularitySortWindow sortWindow)
        {
            var windows = show.popularity?.windows;
            if (windows == null)
            {
                return 0;
            }

            return sortWindow switch
            {
                PopularitySortWindow.Hours48 => windows.hours_48h.hot_score,
                PopularitySortWindow.Days7 => windows.days_7d.hot_score,
                _ => windows.days_30d.hot_score,
            };
        }

        private static long GetSortWindowPlays(Show show, PopularitySortWindow sortWindow)
        {
            var windows = show.popularity?.windows;
            if (windows == null)
            {
                return 0;
            }

            return sortWindow switch
            {
                PopularitySortWindow.Hours48 => windows.hours_48h.plays,
                PopularitySortWindow.Days7 => windows.days_7d.plays,
                _ => windows.days_30d.plays,
            };
        }

        private static string GetShowPopularityCacheKey(
            string baseKey,
            int limit,
            PopularitySortWindow sortWindow
        )
        {
            if (sortWindow == PopularitySortWindow.Days30)
            {
                return $"{LegacyListPrefix}{baseKey}:{limit}";
            }

            return $"{LegacyListPrefix}{baseKey}:{limit}:sort:{ToSortWindowToken(sortWindow)}";
        }

        private static string ToSortWindowToken(PopularitySortWindow sortWindow)
        {
            return sortWindow switch
            {
                PopularitySortWindow.Hours48 => "48h",
                PopularitySortWindow.Days7 => "7d",
                _ => "30d",
            };
        }

        private async Task<Dictionary<Guid, Show>> LoadShowDetailsByUuid(
            IEnumerable<Guid> showUuids,
            IReadOnlyDictionary<Guid, Features>? featuresByArtistUuid
        )
        {
            var uuids = showUuids.Distinct().ToArray();
            if (uuids.Length == 0)
            {
                return new Dictionary<Guid, Show>();
            }

            var shows = (
                await db.WithConnection(con =>
                    con.QueryAsync<Show, VenueWithShowCount, Tour, Era, Year, Show>(
                        @"
                SELECT
                    s.*,
                    a.uuid as artist_uuid,
                    cnt.max_updated_at as most_recent_source_updated_at,
                    cnt.source_count,
                    cnt.has_soundboard_source,
                    cnt.has_flac as has_streamable_flac_source,
                    v.uuid as venue_uuid,
                    t.uuid as tour_uuid,
                    y.uuid as year_uuid,
                    v.*,
                    a.uuid as artist_uuid,
                    COALESCE(venue_counts.shows_at_venue, 0) as shows_at_venue,
                    t.*,
                    a.uuid as artist_uuid,
                    e.*,
                    a.uuid as artist_uuid,
                    y.*,
                    a.uuid as artist_uuid
                FROM
                    shows s
                    JOIN artists a ON s.artist_id = a.id
                    LEFT JOIN venues v ON s.venue_id = v.id
                    LEFT JOIN tours t ON s.tour_id = t.id
                    LEFT JOIN eras e ON s.era_id = e.id
                    LEFT JOIN years y ON s.year_id = y.id

                    INNER JOIN show_source_information cnt ON cnt.show_id = s.id
                    LEFT JOIN venue_show_counts venue_counts ON venue_counts.id = s.venue_id
                WHERE
                    s.uuid = ANY(@uuids)
            ",
                        (show, venue, tour, era, year) =>
                        {
                            show.venue = venue;

                            var includeTours = true;
                            var includeEras = true;
                            var includeYears = true;
                            if (
                                featuresByArtistUuid != null
                                && featuresByArtistUuid.TryGetValue(
                                    show.artist_uuid,
                                    out var features
                                )
                            )
                            {
                                includeTours = features.tours;
                                includeEras = features.eras;
                                includeYears = features.years;
                            }

                            if (includeTours)
                            {
                                show.tour = tour;
                            }

                            if (includeEras)
                            {
                                show.era = era;
                            }

                            if (includeYears)
                            {
                                show.year = year;
                            }

                            return show;
                        },
                        new { uuids }
                    )
                )
            ).ToList();

            return shows.ToDictionary(show => show.uuid, show => show);
        }

        private async Task<IReadOnlyList<PopularYearListItem>> ComputePopularYears(int limit)
        {
            var map = await ComputeGlobalYearPopularityMap(legacyArtistsOnly: true);
            var rows = await db.WithConnection(con =>
                con.QueryAsync<PopularityYearRow>(
                    "SELECT y.uuid year_uuid,y.year,a.uuid artist_uuid,a.name artist_name FROM years y JOIN artists a ON a.id=y.artist_id WHERE y.uuid=ANY(@ids)",
                    new { ids = map.Keys.ToArray() }
                )
            );
            var ordered = rows.Select(row => new PopularYearListItem
                {
                    year_uuid = row.year_uuid,
                    year = row.year,
                    artist_uuid = row.artist_uuid,
                    artist_name = row.artist_name,
                    plays_30d = map[row.year_uuid].windows.days_30d.plays,
                    plays_48h = map[row.year_uuid].windows.hours_48h.plays,
                    trend_ratio = map[row.year_uuid].trend_ratio,
                    popularity = map[row.year_uuid],
                })
                .OrderByDescending(item => item.popularity.windows.days_30d.hot_score)
                .ThenByDescending(item => item.plays_30d)
                .Take(limit)
                .ToList();
            AssignRanks(ordered);
            return ordered;
        }

        private async Task<IReadOnlyList<PopularYearListItem>> ComputeTrendingYears(int limit)
        {
            var items = await ComputePopularYears(int.MaxValue);
            var filtered = items
                .Where(item =>
                    item.plays_48h >= YearTrendingPlays48hFloor
                    && item.plays_30d >= YearTrendingPlays30dFloor
                )
                .OrderByDescending(item => item.trend_ratio)
                .ThenByDescending(item => item.popularity.windows.days_30d.hot_score)
                .Take(limit)
                .ToList();

            AssignRanks(filtered);
            return filtered;
        }

        private Dictionary<Guid, PopularityMetrics> BuildMetricsMap(IEnumerable<PopularityRow> rows)
        {
            var metrics = rows.Select(row => new
                {
                    row.uuid,
                    metrics = CreateMetrics(
                        row.plays_30d,
                        row.plays_7d,
                        row.plays_6h,
                        row.plays_48h,
                        row.plays_90d,
                        row.seconds_30d,
                        row.seconds_7d,
                        row.seconds_48h
                    ),
                })
                .ToList();

            ApplyMomentumScores(metrics.Select(item => item.metrics).ToList());

            return metrics.ToDictionary(item => item.uuid, item => item.metrics);
        }

        private Dictionary<Guid, CachedShowPopularity> BuildShowPopularityCacheMap(
            IEnumerable<PopularityShowCacheRow> rows
        )
        {
            var metrics = rows.Select(row => new
                {
                    row.uuid,
                    weighted_penalized_plays_7d = row.weighted_penalized_plays_7d,
                    metrics = CreateMetrics(
                        row.plays_30d,
                        row.plays_7d,
                        row.plays_6h,
                        row.plays_48h,
                        row.plays_90d,
                        row.seconds_30d,
                        row.seconds_7d,
                        row.seconds_48h
                    ),
                })
                .ToList();

            ApplyMomentumScores(metrics.Select(item => item.metrics).ToList());

            return metrics.ToDictionary(
                item => item.uuid,
                item =>
                {
                    var raw = item.metrics.momentum_score;
                    var ratio = ShowMomentumScoring.ComputeOtdPenaltyRatio(
                        item.weighted_penalized_plays_7d,
                        item.metrics.windows.days_7d.plays
                    );
                    var organic = ShowMomentumScoring.ComputeOrganicMomentumScore(raw, ratio);

                    return new CachedShowPopularity
                    {
                        windows = item.metrics.windows,
                        trend_ratio = item.metrics.trend_ratio,
                        momentum_score = raw,
                        plays_6h = item.metrics.plays_6h,
                        plays_90d = item.metrics.plays_90d,
                        momentum = new CachedShowMomentum
                        {
                            raw = raw,
                            organic = organic,
                            otd_penalty_ratio_7d = ratio,
                        },
                    };
                }
            );
        }

        internal static PopularityMetrics CreateMetrics(
            long plays30d,
            long plays7d,
            long plays6h,
            long plays48h,
            long plays90d,
            double seconds30d,
            double seconds7d,
            double seconds48h
        )
        {
            return new PopularityMetrics
            {
                windows = new PopularityWindows
                {
                    days_30d = new PopularityWindowMetrics
                    {
                        plays = plays30d,
                        hours = seconds30d / 3600.0,
                        hot_score = Math.Sqrt(Math.Max(plays30d, 0)),
                    },
                    days_7d = new PopularityWindowMetrics
                    {
                        plays = plays7d,
                        hours = seconds7d / 3600.0,
                        hot_score = Math.Sqrt(Math.Max(plays7d, 0)),
                    },
                    hours_48h = new PopularityWindowMetrics
                    {
                        plays = plays48h,
                        hours = seconds48h / 3600.0,
                        hot_score = Math.Sqrt(Math.Max(plays48h, 0)),
                    },
                },
                plays_6h = plays6h,
                plays_90d = plays90d,
                trend_ratio = ComputeTrendRatio(plays48h, plays90d),
                momentum_score = 0,
            };
        }

        internal static double ComputeTrendRatio(long plays48h, long plays90d)
        {
            if (plays90d <= 0)
            {
                return 0;
            }

            return (plays48h / 48.0) / (plays90d / 2160.0);
        }

        internal static double ComputeShortTrendRatio(long plays6h, long plays7d)
        {
            if (plays7d <= 0)
            {
                return 0;
            }

            return (plays6h / 6.0) / (plays7d / 168.0);
        }

        // When supplied, shortTrends[i] replaces the six-hour ratio for metrics[i].
        internal static void ApplyMomentumScores(
            IReadOnlyList<PopularityMetrics> metrics,
            IReadOnlyList<double>? shortTrends = null
        )
        {
            var scores = CalculateMomentumScores(metrics, shortTrends);
            for (var i = 0; i < metrics.Count; i++)
            {
                metrics[i].momentum_score = scores[i];
            }
        }

        private static double ShortTrend(PopularityMetrics metrics) =>
            ComputeShortTrendRatio(metrics.plays_6h, metrics.windows.days_7d.plays);

        private static double Momentum(double trend, double shortTrend, double hot) =>
            Math.Clamp(0.6 * trend + 0.2 * shortTrend + 0.2 * hot, 0, 1);

        // Rank a collection on the artist scale without adding it to the artist population.
        internal static double MomentumAgainstArtists(
            PopularityMetrics collection,
            IReadOnlyList<PopularityMetrics> artists
        )
        {
            double Rank(Func<PopularityMetrics, double> measure)
            {
                var value = measure(collection);
                // PercentileRanks assigns ties the first rank, or 0.5 for a uniform population.
                if (artists.All(artist => measure(artist) == value))
                {
                    return artists.Count == 1 ? 1 : 0.5;
                }

                var lower = artists.Count(artist => measure(artist) < value);
                return Math.Min(1, lower / (double)Math.Max(1, artists.Count - 1));
            }

            return Momentum(
                Rank(item => item.trend_ratio),
                Rank(ShortTrend),
                Rank(item => item.windows.days_30d.hot_score)
            );
        }

        internal static double[] CalculateMomentumScores(
            IReadOnlyList<PopularityMetrics> metrics,
            IReadOnlyList<double>? shortTrends = null
        )
        {
            if (metrics.Count == 0)
            {
                return [];
            }

            if (metrics.Count == 1)
            {
                return [1];
            }

            var trendRanks = PercentileRanks(metrics.Select(item => item.trend_ratio).ToList());
            var hotRanks = PercentileRanks(
                metrics.Select(item => item.windows.days_30d.hot_score).ToList()
            );
            var shortTrendRanks = PercentileRanks(
                shortTrends ?? metrics.Select(ShortTrend).ToArray()
            );

            var scores = new double[metrics.Count];
            for (var i = 0; i < metrics.Count; i++)
            {
                var trendNorm = trendRanks[i];
                var hotNorm = hotRanks[i];
                var shortNorm = shortTrendRanks[i];
                scores[i] = Momentum(trendNorm, shortNorm, hotNorm);
            }

            return scores;
        }

        private static IReadOnlyList<double> PercentileRanks(IReadOnlyList<double> values)
        {
            if (values.Count > 1 && values.All(value => value == values[0]))
            {
                return Enumerable.Repeat(0.5, values.Count).ToList();
            }

            var indexed = values.Select((value, index) => new { value, index }).ToList();
            indexed.Sort((a, b) => a.value.CompareTo(b.value));

            var ranks = new double[values.Count];
            var currentRank = 1;

            for (var i = 0; i < indexed.Count; i++)
            {
                if (i > 0 && indexed[i].value != indexed[i - 1].value)
                {
                    currentRank = i + 1;
                }

                var percentRank = (currentRank - 1) / (double)(values.Count - 1);
                ranks[indexed[i].index] = percentRank;
            }

            return ranks;
        }

        private void AssignRanks<T>(IReadOnlyList<T> items)
            where T : class
        {
            for (var i = 0; i < items.Count; i++)
            {
                switch (items[i])
                {
                    case PopularArtistListItem artist:
                        artist.rank = i + 1;
                        break;
                    case PopularYearListItem year:
                        year.rank = i + 1;
                        break;
                    default:
                        logger.LogWarning("Unknown list item type for rank assignment.");
                        break;
                }
            }
        }

        private class PopularityRow
        {
            public Guid uuid { get; set; }
            public long plays_30d { get; set; }
            public long plays_7d { get; set; }
            public long plays_48h { get; set; }
            public long plays_6h { get; set; }
            public long plays_90d { get; set; }
            public long seconds_30d { get; set; }
            public long seconds_7d { get; set; }
            public long seconds_48h { get; set; }
        }

        private class PopularityArtistRow
        {
            public Guid artist_uuid { get; set; }
            public string name { get; set; } = string.Empty;
            public long plays_30d { get; set; }
            public long plays_7d { get; set; }
            public long plays_48h { get; set; }
            public long plays_6h { get; set; }
            public long plays_90d { get; set; }
            public long seconds_30d { get; set; }
            public long seconds_7d { get; set; }
            public long seconds_48h { get; set; }
        }

        private class PopularityShowCacheRow
        {
            public Guid uuid { get; set; }
            public long plays_30d { get; set; }
            public long plays_7d { get; set; }
            public long plays_48h { get; set; }
            public long plays_6h { get; set; }
            public long plays_90d { get; set; }
            public long seconds_30d { get; set; }
            public long seconds_7d { get; set; }
            public long seconds_48h { get; set; }
            public double weighted_penalized_plays_7d { get; set; }
        }

        private class PopularityYearRow
        {
            public Guid year_uuid { get; set; }
            public string year { get; set; } = string.Empty;
            public Guid artist_uuid { get; set; }
            public string artist_name { get; set; } = string.Empty;
        }
    }
}

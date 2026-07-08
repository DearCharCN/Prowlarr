using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Definitions;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Validation;
using Prowlarr.Http;
using Prowlarr.Http.Extensions;
using Prowlarr.Http.REST;

namespace Prowlarr.Api.V1.Search
{
    [V1ApiController]
    public class SearchController : RestController<ReleaseResource>
    {
        private readonly IReleaseSearchService _releaseSearchService;
        private readonly IDownloadService _downloadService;
        private readonly IIndexerFactory _indexerFactory;
        private readonly IDownloadMappingService _downloadMappingService;
        private readonly IMTeamAdditionalDataScheduler _additionalDataScheduler;
        private readonly Logger _logger;

        private readonly ICached<ReleaseInfo> _remoteReleaseCache;
        private readonly ICached<SearchMediaInfoProgress> _mediaInfoProgressCache;

        public SearchController(IReleaseSearchService releaseSearchService, IDownloadService downloadService, IIndexerFactory indexerFactory, IDownloadMappingService downloadMappingService, IMTeamAdditionalDataScheduler additionalDataScheduler, ICacheManager cacheManager, Logger logger)
        {
            _releaseSearchService = releaseSearchService;
            _downloadService = downloadService;
            _indexerFactory = indexerFactory;
            _downloadMappingService = downloadMappingService;
            _additionalDataScheduler = additionalDataScheduler;
            _logger = logger;

            PostValidator.RuleFor(s => s.IndexerId).ValidId();
            PostValidator.RuleFor(s => s.Guid).NotEmpty();

            _remoteReleaseCache = cacheManager.GetCache<ReleaseInfo>(GetType(), "remoteReleases");
            _mediaInfoProgressCache = cacheManager.GetCache<SearchMediaInfoProgress>(GetType(), "mediaInfoProgress");
        }

        [NonAction]
        public override ReleaseResource GetResourceById(int id)
        {
            throw new NotImplementedException();
        }

        [HttpPost]
        [Consumes("application/json")]
        [Produces("application/json")]
        public async Task<ActionResult<ReleaseResource>> GrabRelease([FromBody] ReleaseResource release)
        {
            ValidateResource(release);

            var releaseInfo = _remoteReleaseCache.Find(GetCacheKey(release));

            if (releaseInfo == null)
            {
                _logger.Debug("Couldn't find requested release in cache, cache timeout probably expired.");

                throw new NzbDroneClientException(HttpStatusCode.NotFound, "Couldn't find requested release in cache, try searching again");
            }

            var indexerDef = _indexerFactory.Get(release.IndexerId);
            var source = Request.GetSource();
            var host = Request.GetHostName();

            try
            {
                await _downloadService.SendReportToClient(releaseInfo, source, host, indexerDef.Redirect, release.DownloadClientId);
            }
            catch (ReleaseDownloadException ex)
            {
                _logger.Error(ex, "Getting release from indexer failed");

                throw new NzbDroneClientException(HttpStatusCode.Conflict, "Getting release from indexer failed");
            }

            return Ok(release);
        }

        [HttpPost("bulk")]
        [Consumes("application/json")]
        [Produces("application/json")]
        public async Task<ActionResult<ReleaseResource>> GrabReleases([FromBody] List<ReleaseResource> releases)
        {
            releases.ForEach(release => ValidateResource(release));

            var source = Request.GetSource();
            var host = Request.GetHostName();

            var grabbedReleases = new List<ReleaseResource>();

            var groupedReleases = releases.GroupBy(r => r.IndexerId).ToList();

            foreach (var indexerReleases in groupedReleases)
            {
                var indexerDef = _indexerFactory.Get(indexerReleases.Key);

                foreach (var release in indexerReleases)
                {
                    var releaseInfo = _remoteReleaseCache.Find(GetCacheKey(release));

                    if (releaseInfo == null)
                    {
                        _logger.Error("Couldn't find requested release in cache, cache timeout probably expired.");

                        continue;
                    }

                    try
                    {
                        await _downloadService.SendReportToClient(releaseInfo, source, host, indexerDef.Redirect, null);
                    }
                    catch (ReleaseDownloadException ex)
                    {
                        _logger.Error(ex, "Getting release from indexer failed");

                        continue;
                    }
                    catch (DownloadClientException ex)
                    {
                        _logger.Error(ex, "Failed to send grabbed release to download client");

                        continue;
                    }

                    grabbedReleases.Add(release);
                }
            }

            if (!grabbedReleases.Any())
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, "Failed to grab any release");
            }

            return Ok(grabbedReleases);
        }

        [HttpPost("mediaInfo")]
        [Consumes("application/json")]
        [Produces("application/json")]
        public ActionResult<ReleaseMediaInfoResource> GetReleaseMediaInfo([FromBody] ReleaseMediaInfoResource release)
        {
            if (release == null || release.Guid.IsNullOrWhiteSpace() || release.IndexerId <= 0)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, "Invalid release mediaInfo request");
            }

            var cachedReleaseInfo = _remoteReleaseCache.Find(GetCacheKey(release.IndexerId, release.Guid));

            if (cachedReleaseInfo == null)
            {
                _logger.Debug("Couldn't find requested release mediaInfo source in cache, cache timeout probably expired.");

                throw new NzbDroneClientException(HttpStatusCode.NotFound, "Couldn't find requested release in cache, try searching again");
            }

            var releaseInfo = (ReleaseInfo)cachedReleaseInfo.Clone();
            releaseInfo.MediaInfoHandleId = release.MediaInfoHandleId;

            var mediaInfoSearchId = release.MediaInfoSearchId.IsNullOrWhiteSpace() ? cachedReleaseInfo.MediaInfoSearchId : release.MediaInfoSearchId;
            var indexerDef = _indexerFactory.Get(release.IndexerId);
            var indexer = _indexerFactory.GetInstance(indexerDef);
            _logger.Debug("Prowlarr mediaInfo request received: source {0}, host {1}, guid {2}, indexer {3}, existing handle {4}, search {5}, current status {6}",
                Request.GetSource(),
                Request.GetHostName(),
                release.Guid,
                release.IndexerId,
                release.MediaInfoHandleId,
                mediaInfoSearchId,
                cachedReleaseInfo.MediaInfoStatus);

            if (indexer is IIndexerMediaInfoEnricher mediaInfoEnricher)
            {
                releaseInfo = mediaInfoEnricher.RequestReleaseMediaInfo(releaseInfo, release.MediaInfoHandleId, mediaInfoSearchId);
            }
            else if (releaseInfo.MediaInfoStatus == "pending")
            {
                releaseInfo.MediaInfoStatus = "unavailable";
            }

            ApplyMediaInfoProgress(releaseInfo, mediaInfoSearchId);
            CopySharedMediaInfoState(releaseInfo, cachedReleaseInfo);
            _remoteReleaseCache.Set(GetCacheKey(release.IndexerId, release.Guid), cachedReleaseInfo, TimeSpan.FromMinutes(30));
            _logger.Debug("Prowlarr mediaInfo request completed: guid {0}, indexer {1}, status {2}, handle {3}, progress {4}/{5} {6}",
                releaseInfo.Guid,
                releaseInfo.IndexerId,
                releaseInfo.MediaInfoStatus,
                releaseInfo.MediaInfoHandleId,
                releaseInfo.MediaInfoProgressCompleted,
                releaseInfo.MediaInfoProgressTotal,
                releaseInfo.MediaInfoProgressStatus);

            return Ok(new ReleaseMediaInfoResource
            {
                Guid = releaseInfo.Guid,
                IndexerId = releaseInfo.IndexerId,
                Languages = releaseInfo.Languages,
                Subs = releaseInfo.Subs,
                AudioInfo = releaseInfo.AudioInfo,
                MediaInfoStatus = releaseInfo.MediaInfoStatus,
                MediaInfoHandleId = releaseInfo.MediaInfoHandleId,
                MediaInfoSearchId = releaseInfo.MediaInfoSearchId,
                MediaInfoProgressStatus = releaseInfo.MediaInfoProgressStatus,
                MediaInfoProgressCompleted = releaseInfo.MediaInfoProgressCompleted,
                MediaInfoProgressTotal = releaseInfo.MediaInfoProgressTotal
            });
        }

        [HttpPost("mediaInfo/cancel")]
        [Consumes("application/json")]
        [Produces("application/json")]
        public IActionResult CancelReleaseMediaInfo([FromBody] ReleaseMediaInfoCancelResource release)
        {
            _logger.Debug("Prowlarr mediaInfo cancel requested: source {0}, host {1}, handle {2}",
                Request.GetSource(),
                Request.GetHostName(),
                release?.MediaInfoHandleId);

            _additionalDataScheduler.Cancel(release?.MediaInfoHandleId);
            return Ok();
        }

        [HttpGet]
        [Produces("application/json")]
        public Task<List<ReleaseResource>> GetAll([FromQuery] SearchResource payload)
        {
            return GetSearchReleases(payload);
        }

        private async Task<List<ReleaseResource>> GetSearchReleases([FromQuery] SearchResource payload)
        {
            try
            {
                var request = new NewznabRequest
                {
                    q = payload.Query,
                    t = payload.Type,
                    source = "Prowlarr",
                    cat = string.Join(",", payload.Categories),
                    server = Request.GetServerUrl(),
                    host = Request.GetHostName(),
                    limit = payload.Limit,
                    offset = payload.Offset
                };

                request.QueryToParams();

                var result = await _releaseSearchService.Search(request, payload.IndexerIds, true);
                var releases = result.Releases;

                return MapReleases(releases, Request.GetServerUrl());
            }
            catch (SearchFailedException ex)
            {
                throw new NzbDroneClientException(HttpStatusCode.BadRequest, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Search failed: " + ex.Message);
            }

            return new List<ReleaseResource>();
        }

        protected virtual List<ReleaseResource> MapReleases(IEnumerable<ReleaseInfo> releases, string serverUrl)
        {
            var result = new List<ReleaseResource>();
            var releaseList = releases.ToList();
            var mediaInfoProgress = CreateMediaInfoProgress(releaseList);

            foreach (var releaseInfo in releaseList)
            {
                if (mediaInfoProgress != null)
                {
                    SetMediaInfoProgress(releaseInfo, mediaInfoProgress);
                }

                var release = releaseInfo.ToResource();

                _remoteReleaseCache.Set(GetCacheKey(release), releaseInfo, TimeSpan.FromMinutes(30));
                release.DownloadUrl = release.DownloadUrl.IsNotNullOrWhiteSpace() ? _downloadMappingService.ConvertToProxyLink(new Uri(release.DownloadUrl), serverUrl, release.IndexerId, release.Title).AbsoluteUri : null;
                release.MagnetUrl = release.MagnetUrl.IsNotNullOrWhiteSpace() ? _downloadMappingService.ConvertToProxyLink(new Uri(release.MagnetUrl), serverUrl, release.IndexerId, release.Title).AbsoluteUri : null;

                result.Add(release);
            }

            _remoteReleaseCache.ClearExpired();

            return result;
        }

        private SearchMediaInfoProgress CreateMediaInfoProgress(List<ReleaseInfo> releases)
        {
            if (releases.All(x => x.MediaInfoStatus.IsNullOrWhiteSpace()))
            {
                return null;
            }

            var pendingCount = releases.Count(x => x.MediaInfoStatus == "pending");
            var completedReleaseKeys = new HashSet<string>(
                releases
                    .Where(x => x.MediaInfoStatus != "pending")
                    .Select(GetMediaInfoProgressReleaseKey)
                    .Where(x => x.IsNotNullOrWhiteSpace()),
                StringComparer.OrdinalIgnoreCase);

            var progress = new SearchMediaInfoProgress
            {
                Id = Guid.NewGuid().ToString("N"),
                Status = pendingCount > 0 ? "pending" : "completed",
                Completed = releases.Count - pendingCount,
                Total = releases.Count,
                CompletedReleaseKeys = completedReleaseKeys
            };

            _mediaInfoProgressCache.Set(progress.Id, progress, TimeSpan.FromMinutes(30));

            return progress;
        }

        private void ApplyMediaInfoProgress(ReleaseInfo releaseInfo, string mediaInfoSearchId)
        {
            if (mediaInfoSearchId.IsNullOrWhiteSpace())
            {
                return;
            }

            var progress = _mediaInfoProgressCache.Find(mediaInfoSearchId);

            if (progress == null)
            {
                var total = Math.Max(releaseInfo.MediaInfoProgressTotal, 1);
                progress = new SearchMediaInfoProgress
                {
                    Id = mediaInfoSearchId,
                    Status = "pending",
                    Completed = Math.Min(releaseInfo.MediaInfoProgressCompleted, total),
                    Total = total,
                    CompletedReleaseKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                };
            }

            progress.CompletedReleaseKeys ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var releaseKey = GetMediaInfoProgressReleaseKey(releaseInfo);

            if (releaseInfo.MediaInfoStatus != "pending" &&
                releaseKey.IsNotNullOrWhiteSpace() &&
                progress.CompletedReleaseKeys.Add(releaseKey))
            {
                progress.Completed = Math.Min(progress.Completed + 1, progress.Total);
            }

            if (progress.Completed >= progress.Total)
            {
                progress.Status = "completed";
            }
            else
            {
                progress.Status = "pending";
            }

            _mediaInfoProgressCache.Set(progress.Id, progress, TimeSpan.FromMinutes(30));
            SetMediaInfoProgress(releaseInfo, progress);
        }

        private static void SetMediaInfoProgress(ReleaseInfo releaseInfo, SearchMediaInfoProgress progress)
        {
            releaseInfo.MediaInfoSearchId = progress.Id;
            releaseInfo.MediaInfoProgressStatus = progress.Status;
            releaseInfo.MediaInfoProgressCompleted = progress.Completed;
            releaseInfo.MediaInfoProgressTotal = progress.Total;
        }

        private static void CopySharedMediaInfoState(ReleaseInfo source, ReleaseInfo target)
        {
            target.Languages = source.Languages;
            target.Subs = source.Subs;
            target.AudioInfo = source.AudioInfo;
            target.MediaInfoStatus = source.MediaInfoStatus;

            if (target.MediaInfoSearchId.IsNotNullOrWhiteSpace() &&
                target.MediaInfoSearchId == source.MediaInfoSearchId)
            {
                target.MediaInfoProgressStatus = source.MediaInfoProgressStatus;
                target.MediaInfoProgressCompleted = source.MediaInfoProgressCompleted;
                target.MediaInfoProgressTotal = source.MediaInfoProgressTotal;
            }

            target.MediaInfoHandleId = null;
        }

        private static string GetMediaInfoProgressReleaseKey(ReleaseInfo releaseInfo)
        {
            return releaseInfo == null ? null : GetMediaInfoProgressReleaseKey(releaseInfo.IndexerId, releaseInfo.Guid);
        }

        private static string GetMediaInfoProgressReleaseKey(int indexerId, string guid)
        {
            return guid.IsNullOrWhiteSpace() ? null : string.Concat(indexerId, "_", guid);
        }

        private string GetCacheKey(ReleaseResource resource)
        {
            return GetCacheKey(resource.IndexerId, resource.Guid);
        }

        private string GetCacheKey(int indexerId, string guid)
        {
            return string.Concat(indexerId, "_", guid);
        }
    }

    public class SearchMediaInfoProgress
    {
        public string Id { get; set; }
        public string Status { get; set; }
        public int Completed { get; set; }
        public int Total { get; set; }
        public HashSet<string> CompletedReleaseKeys { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }
}

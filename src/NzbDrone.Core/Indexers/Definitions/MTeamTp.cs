using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentValidation;
using Newtonsoft.Json;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.Indexers.Exceptions;
using NzbDrone.Core.Indexers.Settings;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.Indexers.Definitions;

public class MTeamTp : TorrentIndexerBase<MTeamTpSettings>, IIndexerMediaInfoEnricher
{
    public override string Name => "M-Team - TP";
    public override string[] IndexerUrls => new[]
    {
        "https://kp.m-team.cc/",
        "https://tp.m-team.cc/",
        "https://pt.m-team.cc/"
    };
    public override string Description => "M-Team TP (MTTP) is a CHINESE Private Torrent Tracker for HD MOVIES / TV / 3X";
    public override string Language => "zh-CN";
    public override DownloadProtocol Protocol => DownloadProtocol.Torrent;
    public override IndexerPrivacy Privacy => IndexerPrivacy.Private;
    public override int PageSize => 100;
    public override TimeSpan RateLimit => TimeSpan.FromSeconds(5);
    public override IndexerCapabilities Capabilities => SetCapabilities();

    public const string UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/87.0.4280.88 Safari/537.35";
    private readonly ICached<string> _mediaInfoCache;
    private readonly IMTeamAdditionalDataScheduler _additionalDataScheduler;

    public MTeamTp(IIndexerHttpClient httpClient, IEventAggregator eventAggregator, IIndexerStatusService indexerStatusService, IConfigService configService, ICacheManager cacheManager, IMTeamAdditionalDataScheduler additionalDataScheduler, Logger logger)
        : base(httpClient, eventAggregator, indexerStatusService, configService, logger)
    {
        _mediaInfoCache = cacheManager.GetCache<string>(GetType(), "MediaInfo");
        _additionalDataScheduler = additionalDataScheduler;
    }

    public override IIndexerRequestGenerator GetRequestGenerator()
    {
        return new MTeamTpRequestGenerator(Settings, Capabilities, BuildApiUrl(Settings));
    }

    public override IParseIndexerResponse GetParser()
    {
        return new MTeamTpParser(Settings, Capabilities.Categories, BuildApiUrl(Settings), _mediaInfoCache);
    }

    public override async Task<IndexerDownloadResponse> Download(Uri link)
    {
        var request = new HttpRequestBuilder(link.ToString())
            .SetHeader("x-api-key", Settings.ApiKey)
            .Accept(HttpAccept.Json)
            .Post()
            .Build();

        request.Headers.UserAgent = UserAgent;

        var response = await _httpClient.ExecuteProxiedAsync(request, Definition);

        if (!STJson.TryDeserialize<MTeamTpApiDownloadTokenResponse>(response.Content, out var jsonResponse))
        {
            throw new ReleaseDownloadException("Invalid response received from M-Team, not a valid JSON");
        }

        if (jsonResponse.Data.IsNullOrWhiteSpace())
        {
            throw new ReleaseDownloadException($"Unable to find download link for: {link}");
        }

        return await base.Download(new Uri(jsonResponse.Data));
    }

    public ReleaseInfo EnrichReleaseMediaInfo(ReleaseInfo releaseInfo)
    {
        if (releaseInfo == null)
        {
            return null;
        }

        if (releaseInfo.MediaInfoId.IsNullOrWhiteSpace() ||
            !int.TryParse(releaseInfo.MediaInfoId, out var torrentId))
        {
            releaseInfo.MediaInfoStatus = "unavailable";
            return releaseInfo;
        }

        var mediaInfo = FetchMediaInfo(torrentId, out var retryable);

        if (mediaInfo.IsNullOrWhiteSpace())
        {
            releaseInfo.MediaInfoStatus = retryable ? "pending" : "unavailable";
            return releaseInfo;
        }

        return ApplyMediaInfo(releaseInfo, mediaInfo);
    }

    public ReleaseInfo RequestReleaseMediaInfo(ReleaseInfo releaseInfo, string existingHandleId = null, string mediaInfoSearchId = null)
    {
        if (releaseInfo == null)
        {
            return null;
        }

        if (releaseInfo.MediaInfoId.IsNullOrWhiteSpace() ||
            !int.TryParse(releaseInfo.MediaInfoId, out var torrentId))
        {
            releaseInfo.MediaInfoStatus = "unavailable";
            releaseInfo.MediaInfoHandleId = existingHandleId;
            return releaseInfo;
        }

        if (TryApplyCachedMediaInfo(releaseInfo, torrentId))
        {
            _logger.Debug("M-Team additional-data scheduling skipped for torrent {0}; mediaInfo cache hit before task creation", torrentId);
            releaseInfo.MediaInfoHandleId = existingHandleId;
            return releaseInfo;
        }

        var releaseSnapshot = (ReleaseInfo)releaseInfo.Clone();
        _logger.Debug("M-Team additional-data task requested for torrent {0}, release {1}, existing handle {2}, search {3}",
            torrentId,
            releaseInfo.Guid,
            existingHandleId,
            mediaInfoSearchId);

        var schedulerResult = _additionalDataScheduler.Request(new MTeamAdditionalDataRequest
        {
            TaskKey = BuildAdditionalDataTaskKey(torrentId),
            ExistingHandleId = existingHandleId,
            SearchId = mediaInfoSearchId,
            Queue = MTeamAdditionalDataQueueKind.AdditionalData,
            Fetch = endpoint => FetchAdditionalData(releaseSnapshot, torrentId, endpoint)
        });

        releaseInfo.MediaInfoHandleId = schedulerResult.HandleId;
        _logger.Debug("M-Team additional-data scheduler returned for torrent {0}: handle {1}, status {2}, has result {3}",
            torrentId,
            schedulerResult.HandleId,
            schedulerResult.Status,
            schedulerResult.ReleaseInfo != null);

        if (schedulerResult.ReleaseInfo != null && schedulerResult.Status != "pending")
        {
            CopyMediaInfoResult(schedulerResult.ReleaseInfo, releaseInfo);
            releaseInfo.MediaInfoHandleId = schedulerResult.HandleId;
            return releaseInfo;
        }

        releaseInfo.MediaInfoStatus = schedulerResult.Status is "unavailable" or "failed" ? schedulerResult.Status : "pending";
        return releaseInfo;
    }

    public void CancelReleaseMediaInfo(string handleId)
    {
        _additionalDataScheduler.Cancel(handleId);
    }

    private MTeamAdditionalDataFetchResult FetchAdditionalData(ReleaseInfo releaseInfo, int torrentId, MTeamAdditionalDataEndpoint endpoint)
    {
        bool retryable;
        string mediaInfo;

        if (endpoint == MTeamAdditionalDataEndpoint.Detail)
        {
            _logger.Debug("M-Team additional-data task for torrent {0} is using detail endpoint", torrentId);
            mediaInfo = FetchDetailMediaInfo(torrentId, out retryable);
        }
        else
        {
            _logger.Debug("M-Team additional-data task for torrent {0} is using mediaInfo endpoint", torrentId);
            mediaInfo = FetchMediaInfo(torrentId, out retryable, false);
        }

        if (mediaInfo.IsNullOrWhiteSpace())
        {
            if (retryable)
            {
                return MTeamAdditionalDataFetchResult.RateLimit();
            }

            releaseInfo.MediaInfoStatus = "unavailable";
            return MTeamAdditionalDataFetchResult.Unavailable(releaseInfo);
        }

        ApplyMediaInfo(releaseInfo, mediaInfo);

        return releaseInfo.MediaInfoStatus == "available"
            ? MTeamAdditionalDataFetchResult.Available(releaseInfo)
            : MTeamAdditionalDataFetchResult.Unavailable(releaseInfo);
    }

    private bool TryApplyCachedMediaInfo(ReleaseInfo releaseInfo, int torrentId)
    {
        var cachedMediaInfo = _mediaInfoCache.Find(GetMediaInfoCacheKey(torrentId));

        if (cachedMediaInfo.IsNullOrWhiteSpace())
        {
            return false;
        }

        ApplyMediaInfo(releaseInfo, cachedMediaInfo);
        return true;
    }

    private ReleaseInfo ApplyMediaInfo(ReleaseInfo releaseInfo, string mediaInfo)
    {
        var torrent = new MTeamTpApiTorrent
        {
            Id = releaseInfo.MediaInfoId,
            MediaInfo = mediaInfo
        };

        var audioInfo = MTeamTpParser.ParseAudioInfo(torrent);
        var subtitleLanguages = MTeamTpParser.ParseSubtitleLanguages(torrent);

        releaseInfo.AudioInfo = audioInfo;
        releaseInfo.Languages = audioInfo
            .Select(x => x.Language)
            .Where(x => x.IsNotNullOrWhiteSpace())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        releaseInfo.Subs = subtitleLanguages;
        releaseInfo.MediaInfoStatus = audioInfo.Any() || subtitleLanguages.Any() ? "available" : "unavailable";

        return releaseInfo;
    }

    private static void CopyMediaInfoResult(ReleaseInfo source, ReleaseInfo target)
    {
        target.AudioInfo = source.AudioInfo;
        target.Languages = source.Languages;
        target.Subs = source.Subs;
        target.MediaInfoStatus = source.MediaInfoStatus;
    }

    private string BuildAdditionalDataTaskKey(int torrentId)
    {
        return $"{Definition.Id}:{BuildApiUrl(Settings)}:{torrentId}";
    }

    private string GetMediaInfoCacheKey(int torrentId)
    {
        return $"{BuildApiUrl(Settings)}:{torrentId}";
    }

    private string FetchMediaInfo(int torrentId, out bool retryable, bool useHttpRateLimit = true)
    {
        retryable = false;

        var apiUrl = BuildApiUrl(Settings);
        var cacheKey = GetMediaInfoCacheKey(torrentId);
        var cachedMediaInfo = _mediaInfoCache.Find(cacheKey);

        if (cachedMediaInfo.IsNotNullOrWhiteSpace())
        {
            _logger.Debug("M-Team mediaInfo cache hit for torrent {0}; skipping endpoint request", torrentId);
            return cachedMediaInfo;
        }

        _logger.Debug("M-Team mediaInfo endpoint request starting for torrent {0}; local rate-limit wrapper enabled: {1}", torrentId, useHttpRateLimit);
        var requestBuilder = new HttpRequestBuilder(apiUrl)
            .Resource("/api/torrent/mediaInfo")
            .AddQueryParam("id", torrentId)
            .SetHeader("x-api-key", Settings.ApiKey)
            .Accept(HttpAccept.Json)
            .Post();

        if (useHttpRateLimit)
        {
            requestBuilder.WithRateLimit(RateLimit.TotalSeconds);
        }

        var request = requestBuilder.Build();

        request.Headers.UserAgent = UserAgent;

        var mediaInfoIndexerRequest = new IndexerRequest(request);

        try
        {
            var mediaInfoResponse = new IndexerResponse(mediaInfoIndexerRequest, _httpClient.ExecuteProxied(mediaInfoIndexerRequest.HttpRequest, Definition));

            if (mediaInfoResponse.HttpResponse.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _logger.Warn("M-Team mediaInfo request for torrent {0} was rate limited.", torrentId);
                retryable = true;
                return null;
            }

            if (mediaInfoResponse.HttpResponse.HasHttpError)
            {
                _logger.Debug("M-Team mediaInfo request for torrent {0} failed with status {1}", torrentId, mediaInfoResponse.HttpResponse.StatusCode);
                return null;
            }

            if (mediaInfoResponse.HttpResponse.Headers.ContentType?.Contains(HttpAccept.Json.Value) != true)
            {
                _logger.Debug("M-Team mediaInfo request for torrent {0} returned unexpected content type {1}", torrentId, mediaInfoResponse.HttpResponse.Headers.ContentType);
                return null;
            }

            if (!STJson.TryDeserialize<MTeamTpApiMediaInfoResponse>(mediaInfoResponse.Content, out var jsonResponse))
            {
                _logger.Debug("M-Team mediaInfo request for torrent {0} returned invalid JSON", torrentId);
                return null;
            }

            if (jsonResponse?.Message.IsNotNullOrWhiteSpace() == true &&
                jsonResponse.Message.ToUpperInvariant() != "SUCCESS")
            {
                _logger.Debug("M-Team mediaInfo request for torrent {0} failed with API message: {1}", torrentId, jsonResponse.Message);
                retryable = IsMTeamRateLimitMessage(jsonResponse.Message) || jsonResponse.Data.IsNullOrWhiteSpace();
                return null;
            }

            if (jsonResponse?.Data.IsNotNullOrWhiteSpace() == true)
            {
                _mediaInfoCache.Set(cacheKey, jsonResponse.Data, TimeSpan.FromDays(7));
                _logger.Debug("M-Team mediaInfo endpoint request completed for torrent {0}; response has mediaInfo data and was cached", torrentId);
            }
            else
            {
                _logger.Debug("M-Team mediaInfo endpoint request completed for torrent {0}; response had no mediaInfo data", torrentId);
            }

            return jsonResponse?.Data;
        }
        catch (HttpException ex)
        {
            if (ex.Response?.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _logger.Warn("M-Team mediaInfo request for torrent {0} was rate limited.", torrentId);
                retryable = true;
                return null;
            }

            _logger.Debug(ex, "M-Team mediaInfo request for torrent {0} failed", torrentId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "M-Team mediaInfo request for torrent {0} failed", torrentId);
            return null;
        }
    }

    private string FetchDetailMediaInfo(int torrentId, out bool retryable)
    {
        retryable = false;

        var cacheKey = GetMediaInfoCacheKey(torrentId);
        var cachedMediaInfo = _mediaInfoCache.Find(cacheKey);

        if (cachedMediaInfo.IsNotNullOrWhiteSpace())
        {
            _logger.Debug("M-Team detail mediaInfo cache hit for torrent {0}; skipping endpoint request", torrentId);
            return cachedMediaInfo;
        }

        _logger.Debug("M-Team detail endpoint request starting for torrent {0}", torrentId);
        var request = new HttpRequestBuilder(BuildApiUrl(Settings))
            .Resource("/api/torrent/detail")
            .AddQueryParam("id", torrentId)
            .SetHeader("x-api-key", Settings.ApiKey)
            .Accept(HttpAccept.Json)
            .Post()
            .Build();

        request.Headers.UserAgent = UserAgent;

        var detailIndexerRequest = new IndexerRequest(request);

        try
        {
            var detailResponse = new IndexerResponse(detailIndexerRequest, _httpClient.ExecuteProxied(detailIndexerRequest.HttpRequest, Definition));

            if (detailResponse.HttpResponse.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _logger.Warn("M-Team detail request for torrent {0} was rate limited.", torrentId);
                retryable = true;
                return null;
            }

            if (detailResponse.HttpResponse.HasHttpError)
            {
                _logger.Debug("M-Team detail request for torrent {0} failed with status {1}", torrentId, detailResponse.HttpResponse.StatusCode);
                return null;
            }

            if (detailResponse.HttpResponse.Headers.ContentType?.Contains(HttpAccept.Json.Value) != true)
            {
                _logger.Debug("M-Team detail request for torrent {0} returned unexpected content type {1}", torrentId, detailResponse.HttpResponse.Headers.ContentType);
                return null;
            }

            if (!STJson.TryDeserialize<MTeamTpApiDetailResponse>(detailResponse.Content, out var jsonResponse))
            {
                _logger.Debug("M-Team detail request for torrent {0} returned invalid JSON", torrentId);
                return null;
            }

            if (jsonResponse?.Message.IsNotNullOrWhiteSpace() == true &&
                jsonResponse.Message.ToUpperInvariant() != "SUCCESS")
            {
                _logger.Debug("M-Team detail request for torrent {0} failed with API message: {1}", torrentId, jsonResponse.Message);
                retryable = IsMTeamRateLimitMessage(jsonResponse.Message) || jsonResponse.Data?.MediaInfo.IsNullOrWhiteSpace() == true;
                return null;
            }

            if (jsonResponse?.Data?.MediaInfo.IsNotNullOrWhiteSpace() == true)
            {
                _mediaInfoCache.Set(cacheKey, jsonResponse.Data.MediaInfo, TimeSpan.FromDays(7));
                _logger.Debug("M-Team detail endpoint request completed for torrent {0}; response has mediaInfo data and was cached", torrentId);
            }
            else
            {
                _logger.Debug("M-Team detail endpoint request completed for torrent {0}; response had no mediaInfo data", torrentId);
            }

            return jsonResponse?.Data?.MediaInfo;
        }
        catch (HttpException ex)
        {
            if (ex.Response?.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _logger.Warn("M-Team detail request for torrent {0} was rate limited.", torrentId);
                retryable = true;
                return null;
            }

            _logger.Debug(ex, "M-Team detail request for torrent {0} failed", torrentId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "M-Team detail request for torrent {0} failed", torrentId);
            return null;
        }
    }

    private static bool IsMTeamRateLimitMessage(string message)
    {
        if (message.IsNullOrWhiteSpace())
        {
            return false;
        }

        if (message.Contains("\u983B\u7E41", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("\u9891\u7E41", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("\u904E\u65BC", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("\u8FC7\u4E8E", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return message.Contains("頻繁", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("频繁", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("frequent", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("rate", StringComparison.OrdinalIgnoreCase);
    }

    protected override Task<HttpRequest> GetDownloadRequest(Uri link)
    {
        var request = new HttpRequest(link.AbsoluteUri)
        {
            AllowAutoRedirect = true,
            Headers =
            {
                UserAgent = UserAgent
            }
        };

        return Task.FromResult(request);
    }

    protected override bool CheckIfLoginNeeded(HttpResponse httpResponse)
    {
        return false;
    }

    private static IndexerCapabilities SetCapabilities()
    {
        var caps = new IndexerCapabilities
        {
            TvSearchParams = new List<TvSearchParam>
            {
                TvSearchParam.Q, TvSearchParam.Season, TvSearchParam.Ep, TvSearchParam.ImdbId
            },
            MovieSearchParams = new List<MovieSearchParam>
            {
                MovieSearchParam.Q, MovieSearchParam.ImdbId
            },
            MusicSearchParams = new List<MusicSearchParam>
            {
                MusicSearchParam.Q
            },
            BookSearchParams = new List<BookSearchParam>
            {
                BookSearchParam.Q
            }
        };

        caps.Categories.AddCategoryMapping(401, NewznabStandardCategory.MoviesSD, "Movie(電影)/SD");
        caps.Categories.AddCategoryMapping(419, NewznabStandardCategory.MoviesHD, "Movie(電影)/HD");
        caps.Categories.AddCategoryMapping(420, NewznabStandardCategory.MoviesDVD, "Movie(電影)/DVDiSo");
        caps.Categories.AddCategoryMapping(421, NewznabStandardCategory.MoviesBluRay, "Movie(電影)/Blu-Ray");
        caps.Categories.AddCategoryMapping(439, NewznabStandardCategory.MoviesHD, "Movie(電影)/Remux");
        caps.Categories.AddCategoryMapping(403, NewznabStandardCategory.TVSD, "TV Series(影劇/綜藝)/SD");
        caps.Categories.AddCategoryMapping(402, NewznabStandardCategory.TVHD, "TV Series(影劇/綜藝)/HD");
        caps.Categories.AddCategoryMapping(435, NewznabStandardCategory.TVSD, "TV Series(影劇/綜藝)/DVDiSo");
        caps.Categories.AddCategoryMapping(438, NewznabStandardCategory.TVHD, "TV Series(影劇/綜藝)/BD");
        caps.Categories.AddCategoryMapping(404, NewznabStandardCategory.TVDocumentary, "紀錄教育");
        caps.Categories.AddCategoryMapping(405, NewznabStandardCategory.TVAnime, "Anime(動畫)");
        caps.Categories.AddCategoryMapping(407, NewznabStandardCategory.TVSport, "Sports(運動)");
        caps.Categories.AddCategoryMapping(422, NewznabStandardCategory.PC0day, "Software(軟體)");
        caps.Categories.AddCategoryMapping(423, NewznabStandardCategory.PCGames, "PCGame(PC遊戲)");
        caps.Categories.AddCategoryMapping(427, NewznabStandardCategory.BooksEBook, "Study/Edu ebook(教育書面)");
        caps.Categories.AddCategoryMapping(441, NewznabStandardCategory.BooksOther, "Study/Edu video(教育影片)");
        caps.Categories.AddCategoryMapping(442, NewznabStandardCategory.AudioAudiobook, "Study/Edu audio(教育音檔)");
        caps.Categories.AddCategoryMapping(409, NewznabStandardCategory.Other, "Misc(其他)");

        // music
        caps.Categories.AddCategoryMapping(406, NewznabStandardCategory.AudioVideo, "MV(演唱)");
        caps.Categories.AddCategoryMapping(408, NewznabStandardCategory.AudioOther, "Music(AAC/ALAC)");
        caps.Categories.AddCategoryMapping(434, NewznabStandardCategory.Audio, "Music(無損)");

        // adult
        caps.Categories.AddCategoryMapping(410, NewznabStandardCategory.XXX, "AV(有碼)/HD Censored");
        caps.Categories.AddCategoryMapping(429, NewznabStandardCategory.XXX, "AV(無碼)/HD Uncensored");
        caps.Categories.AddCategoryMapping(424, NewznabStandardCategory.XXXSD, "AV(有碼)/SD Censored");
        caps.Categories.AddCategoryMapping(430, NewznabStandardCategory.XXXSD, "AV(無碼)/SD Uncensored");
        caps.Categories.AddCategoryMapping(426, NewznabStandardCategory.XXXDVD, "AV(無碼)/DVDiSo Uncensored");
        caps.Categories.AddCategoryMapping(437, NewznabStandardCategory.XXXDVD, "AV(有碼)/DVDiSo Censored");
        caps.Categories.AddCategoryMapping(431, NewznabStandardCategory.XXX, "AV(有碼)/Blu-Ray Censored");
        caps.Categories.AddCategoryMapping(432, NewznabStandardCategory.XXX, "AV(無碼)/Blu-Ray Uncensored");
        caps.Categories.AddCategoryMapping(436, NewznabStandardCategory.XXX, "AV(網站)/0Day");
        caps.Categories.AddCategoryMapping(425, NewznabStandardCategory.XXX, "IV(寫真影集)/Video Collection");
        caps.Categories.AddCategoryMapping(433, NewznabStandardCategory.XXXImageSet, "IV(寫真圖集)/Picture Collection");
        caps.Categories.AddCategoryMapping(411, NewznabStandardCategory.XXX, "H-Game(遊戲)");
        caps.Categories.AddCategoryMapping(412, NewznabStandardCategory.XXX, "H-Anime(動畫)");
        caps.Categories.AddCategoryMapping(413, NewznabStandardCategory.XXX, "H-Comic(漫畫)");
        caps.Categories.AddCategoryMapping(440, NewznabStandardCategory.XXX, "AV(Gay)/HD");

        return caps;
    }

    private static string BuildApiUrl(IIndexerSettings settings)
    {
        return $"https://api.{settings.BaseUrl.AsSpan(settings.BaseUrl.IndexOf('.') + 1)}";
    }
}

public class MTeamTpRequestGenerator : IIndexerRequestGenerator
{
    private readonly MTeamTpSettings _settings;
    private readonly IndexerCapabilities _capabilities;
    private readonly string _apiUrl;

    private readonly int[] _trackerAdultCategories = { 410, 429, 424, 430, 426, 437, 431, 432, 436, 425, 433, 411, 412, 413, 440 };

    public MTeamTpRequestGenerator(MTeamTpSettings settings, IndexerCapabilities capabilities, string apiUrl)
    {
        _settings = settings;
        _capabilities = capabilities;
        _apiUrl = apiUrl;
    }

    public IndexerPageableRequestChain GetSearchRequests(MovieSearchCriteria searchCriteria)
    {
        var pageableRequests = new IndexerPageableRequestChain();

        pageableRequests.Add(GetPagedRequests(MTeamTpRequestType.Normal, searchCriteria, searchCriteria.SanitizedSearchTerm, searchCriteria.FullImdbId));

        return pageableRequests;
    }

    public IndexerPageableRequestChain GetSearchRequests(TvSearchCriteria searchCriteria)
    {
        var pageableRequests = new IndexerPageableRequestChain();

        pageableRequests.Add(GetPagedRequests(MTeamTpRequestType.Normal, searchCriteria, searchCriteria.SanitizedTvSearchString, searchCriteria.FullImdbId));

        return pageableRequests;
    }

    public IndexerPageableRequestChain GetSearchRequests(MusicSearchCriteria searchCriteria)
    {
        var pageableRequests = new IndexerPageableRequestChain();

        pageableRequests.Add(GetPagedRequests(MTeamTpRequestType.Normal, searchCriteria, searchCriteria.SanitizedSearchTerm));

        return pageableRequests;
    }

    public IndexerPageableRequestChain GetSearchRequests(BookSearchCriteria searchCriteria)
    {
        var pageableRequests = new IndexerPageableRequestChain();

        pageableRequests.Add(GetPagedRequests(MTeamTpRequestType.Normal, searchCriteria, searchCriteria.SanitizedSearchTerm));

        return pageableRequests;
    }

    public IndexerPageableRequestChain GetSearchRequests(BasicSearchCriteria searchCriteria)
    {
        var pageableRequests = new IndexerPageableRequestChain();

        pageableRequests.Add(GetPagedRequests(MTeamTpRequestType.Normal, searchCriteria, searchCriteria.SanitizedSearchTerm));
        pageableRequests.Add(GetPagedRequests(MTeamTpRequestType.Adult, searchCriteria, searchCriteria.SanitizedSearchTerm));

        return pageableRequests;
    }

    private IEnumerable<IndexerRequest> GetPagedRequests(MTeamTpRequestType mTeamTpRequestType, SearchCriteriaBase searchCriteria, string searchTerm, string imdbId = null)
    {
        var categoryMapping = _capabilities.Categories
            .MapTorznabCapsToTrackers(searchCriteria.Categories)
            .Select(int.Parse)
            .Distinct()
            .ToList();

        var adultCategories = categoryMapping.Where(c => _trackerAdultCategories.Contains(c)).ToList();
        var normalCategories = categoryMapping.Except(adultCategories).ToList();

        switch (mTeamTpRequestType)
        {
            case MTeamTpRequestType.Adult when adultCategories.Any():
                yield return BuildSearchRequest(mTeamTpRequestType, adultCategories, searchTerm, imdbId);
                break;
            case MTeamTpRequestType.Normal when !categoryMapping.Any() || normalCategories.Any():
                yield return BuildSearchRequest(mTeamTpRequestType, normalCategories, searchTerm, imdbId);
                break;
        }
    }

    private IndexerRequest BuildSearchRequest(MTeamTpRequestType requestType, IEnumerable<int> categoryMapping, string searchTerm, string imdbId)
    {
        var request = new HttpRequestBuilder(_apiUrl)
            .Resource("/api/torrent/search")
            .SetHeader("x-api-key", _settings.ApiKey)
            .Accept(HttpAccept.Json)
            .Post()
            .Build();

        var query = new MTeamTpApiSearchQuery
        {
            Mode = requestType,
            Categories = categoryMapping?.Select(x => x.ToString()).ToArray() ?? Array.Empty<string>(),
            PageNumber = 1,
            PageSize = 100
        };

        if (imdbId.IsNotNullOrWhiteSpace())
        {
            query.Imdb = imdbId.Trim();
        }

        if (searchTerm.IsNotNullOrWhiteSpace())
        {
            query.Keyword = searchTerm.Trim();
        }

        if (_settings.FreeleechOnly)
        {
            query.Discount = "FREE";
        }

        request.Headers.ContentType = "application/json";
        request.SetContent(query.ToJson());
        request.ContentSummary = query.ToJson(Formatting.None);
        request.Headers.UserAgent = MTeamTp.UserAgent;

        return new IndexerRequest(request);
    }

    public Func<IDictionary<string, string>> GetCookies { get; set; }
    public Action<IDictionary<string, string>, DateTime?> CookiesUpdater { get; set; }
}

public class MTeamTpParser : IParseIndexerResponse
{
    private readonly MTeamTpSettings _settings;
    private readonly IndexerCapabilitiesCategories _categories;
    private readonly string _apiUrl;
    private readonly ICached<string> _mediaInfoCache;

    public MTeamTpParser(MTeamTpSettings settings, IndexerCapabilitiesCategories categories, string apiUrl, ICached<string> mediaInfoCache)
    {
        _settings = settings;
        _categories = categories;
        _apiUrl = apiUrl;
        _mediaInfoCache = mediaInfoCache;
    }

    public IList<ReleaseInfo> ParseResponse(IndexerResponse indexerResponse)
    {
        var httpResponse = indexerResponse.HttpResponse;

        if (httpResponse.StatusCode != HttpStatusCode.OK)
        {
            throw new IndexerException(indexerResponse, $"Unexpected response status {indexerResponse.HttpResponse.StatusCode} code from indexer request");
        }

        if (!httpResponse.Headers.ContentType.Contains(HttpAccept.Json.Value))
        {
            throw new IndexerException(indexerResponse, $"Unexpected response header {indexerResponse.HttpResponse.Headers.ContentType} from indexer request, expected {HttpAccept.Json.Value}");
        }

        if (!STJson.TryDeserialize<MTeamTpApiResponse>(indexerResponse.Content, out var jsonResponse))
        {
            throw new IndexerException(indexerResponse, "Invalid response received from M-Team, not a valid JSON");
        }

        var releaseInfos = new List<ReleaseInfo>();

        if (jsonResponse?.Data?.Torrents == null)
        {
            if (jsonResponse != null &&
                jsonResponse.Message.IsNotNullOrWhiteSpace() &&
                jsonResponse.Message.ToUpperInvariant() != "SUCCESS")
            {
                throw new IndexerException(indexerResponse, $"Invalid response received from M-Team. Response from API: {jsonResponse.Message}");
            }

            return releaseInfos;
        }

        var torrents = jsonResponse.Data.Torrents.ToList();
        var enrichmentLimit = Math.Max(0, _settings.MediaInfoEnrichmentLimit);
        var pendingMediaInfoCount = 0;

        foreach (var torrent in torrents)
        {
            var torrentId = int.Parse(torrent.Id);
            var infoUrl = $"{_settings.BaseUrl.TrimEnd('/')}/detail/{torrentId}";
            var cachedMediaInfo = _mediaInfoCache.Find($"{_apiUrl}:{torrentId}");

            if (torrent.MediaInfo.IsNullOrWhiteSpace() && cachedMediaInfo.IsNotNullOrWhiteSpace())
            {
                torrent.MediaInfo = cachedMediaInfo;
            }

            var audioInfo = ParseAudioInfo(torrent);
            var subtitleLanguages = ParseSubtitleLanguages(torrent);
            var hasMediaInfo = audioInfo.Any() || subtitleLanguages.Any();
            var shouldRequestMediaInfo = !hasMediaInfo &&
                                         enrichmentLimit > 0 &&
                                         pendingMediaInfoCount < enrichmentLimit;

            if (shouldRequestMediaInfo)
            {
                pendingMediaInfoCount++;
            }

            var release = new TorrentInfo
            {
                Guid = infoUrl,
                Title = CleanTitle(torrent.Name),
                InfoUrl = infoUrl,
                DownloadUrl = GetDownloadUrl(torrentId),
                Categories = _categories.MapTrackerCatToNewznab(torrent.Category),
                Description = torrent.Description,
                Files = int.Parse(torrent.NumFiles),
                Size = long.Parse(torrent.Size),
                Grabs = int.Parse(torrent.Status.TimesCompleted),
                Seeders = int.Parse(torrent.Status.Seeders),
                Peers = int.Parse(torrent.Status.Seeders) + int.Parse(torrent.Status.Leechers),
                DownloadVolumeFactor = torrent.Status.Discount.ToUpperInvariant() switch
                {
                    "FREE" => 0,
                    "_2X_FREE" => 0,
                    "PERCENT_50" => 0.5,
                    "_2X_PERCENT_50" => 0.5,
                    "PERCENT_70" => 0.3,
                    _ => 1
                },
                UploadVolumeFactor = torrent.Status.Discount.ToUpperInvariant() switch
                {
                    "_2X_FREE" => 2,
                    "_2X_PERCENT_50" => 2,
                    _ => 1
                },
                MinimumRatio = 1,
                MinimumSeedTime = 172800, // 2 days
                Languages = audioInfo
                    .Select(x => x.Language)
                    .Where(x => x.IsNotNullOrWhiteSpace())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                Subs = subtitleLanguages,
                AudioInfo = audioInfo,
                MediaInfoId = torrent.Id,
                MediaInfoStatus = hasMediaInfo ? "available" : shouldRequestMediaInfo ? "pending" : null
            };

            if (torrent.Status?.CreatedDate != null &&
                DateTime.TryParseExact($"{torrent.Status.CreatedDate} +08:00", "yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var publishDate))
            {
                release.PublishDate = publishDate;
            }

            releaseInfos.Add(release);
        }

        return releaseInfos
            .OrderByDescending(o => o.PublishDate)
            .ToArray();
    }

    private string GetDownloadUrl(int torrentId)
    {
        var url = new HttpUri(_apiUrl)
            .CombinePath("/api/torrent/genDlToken")
            .AddQueryParam("id", torrentId);

        return url.FullUri;
    }

    private static string CleanTitle(string title)
    {
        title = Regex.Replace(title, @"\s+", " ", RegexOptions.Compiled);

        return title.Trim();
    }

    internal static List<ReleaseAudioInfo> ParseAudioInfo(MTeamTpApiTorrent torrent)
    {
        var audioInfo = new List<ReleaseAudioInfo>();

        AddMediaInfoAudio(audioInfo, torrent.MediaInfo);

        foreach (var property in FindMediaProperties(torrent.AdditionalProperties, IsAudioProperty))
        {
            AddAudioInfo(audioInfo, property.Value, property.Key);
        }

        return audioInfo
            .Where(x => x.Language.IsNotNullOrWhiteSpace() || x.Specification.IsNotNullOrWhiteSpace())
            .GroupBy(x => $"{x.Language?.Trim()}|{x.Specification?.Trim()}", StringComparer.OrdinalIgnoreCase)
            .Select(x => new ReleaseAudioInfo
            {
                Language = x.First().Language?.Trim(),
                Specification = x.First().Specification?.Trim()
            })
            .ToList();
    }

    internal static List<string> ParseSubtitleLanguages(MTeamTpApiTorrent torrent)
    {
        var subtitleLanguages = new List<string>();

        AddMediaInfoSubtitles(subtitleLanguages, torrent.MediaInfo);

        foreach (var property in FindMediaProperties(torrent.AdditionalProperties, IsSubtitleProperty))
        {
            AddSubtitleLanguages(subtitleLanguages, property.Value);
        }

        return subtitleLanguages;
    }

    private static void AddMediaInfoAudio(ICollection<ReleaseAudioInfo> audioInfo, string mediaInfo)
    {
        if (mediaInfo.IsNullOrWhiteSpace())
        {
            return;
        }

        foreach (var columns in GetBdInfoRows(mediaInfo, "AUDIO"))
        {
            if (columns.Count < 3)
            {
                continue;
            }

            var codec = columns[0];
            var language = NormalizeMediaLanguage(columns[1]);
            var description = columns.Count > 3 ? columns.Skip(3).Join(" ") : null;

            AddAudioInfo(audioInfo, new ReleaseAudioInfo
            {
                Language = language,
                Specification = FormatAudioSpecification(codec, description, description)
            });
        }

        foreach (var section in GetMediaInfoSections(mediaInfo, "Audio"))
        {
            var properties = section;
            var language = GetFirstValue(properties, "Language");
            var codec = GetMediaInfoAudioCodec(properties);
            var profile = GetFirstValue(properties, "Format profile", "Format settings", "Title");
            var channelLayout = GetFirstValue(properties, "Channel layout");
            var channels = GetFirstValue(properties, "Channel(s)");

            AddAudioInfo(audioInfo, new ReleaseAudioInfo
            {
                Language = NormalizeMediaLanguage(language),
                Specification = FormatAudioSpecification(codec, channelLayout, channels, profile)
            });
        }
    }

    private static void AddMediaInfoSubtitles(ICollection<string> subtitleLanguages, string mediaInfo)
    {
        if (mediaInfo.IsNullOrWhiteSpace())
        {
            return;
        }

        foreach (var columns in GetBdInfoRows(mediaInfo, "SUBTITLES"))
        {
            if (columns.Count >= 2)
            {
                AddDistinct(subtitleLanguages, NormalizeMediaLanguage(columns[1]));
            }
        }

        foreach (var section in GetMediaInfoSections(mediaInfo, "Text"))
        {
            var properties = section;
            AddDistinct(subtitleLanguages, NormalizeMediaLanguage(GetFirstValue(properties, "Language")));
        }
    }

    private static IEnumerable<IReadOnlyList<string>> GetBdInfoRows(string mediaInfo, string sectionName)
    {
        var inSection = false;

        foreach (var rawLine in Regex.Split(mediaInfo, @"\r?\n"))
        {
            var line = rawLine.Trim();

            if (line.Equals($"{sectionName}:", StringComparison.OrdinalIgnoreCase))
            {
                inSection = true;
                continue;
            }

            if (!inSection)
            {
                continue;
            }

            if (line.IsNullOrWhiteSpace())
            {
                continue;
            }

            if (Regex.IsMatch(line, @"^[A-Z][A-Z ]+:$", RegexOptions.Compiled))
            {
                yield break;
            }

            if (line.StartsWith("Codec", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("---", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var columns = Regex.Split(line, @"\s{2,}")
                .Select(x => x.Trim())
                .Where(x => x.IsNotNullOrWhiteSpace())
                .ToList();

            if (columns.Count > 0)
            {
                yield return columns;
            }
        }
    }

    private static IEnumerable<IReadOnlyDictionary<string, string>> GetMediaInfoSections(string mediaInfo, string sectionName)
    {
        var sectionLines = new List<string>();
        var inSection = false;

        foreach (var rawLine in Regex.Split(mediaInfo, @"\r?\n"))
        {
            var line = rawLine.TrimEnd();

            if (IsMediaInfoSectionHeader(line, sectionName))
            {
                if (inSection && sectionLines.Any())
                {
                    yield return GetMediaInfoProperties(sectionLines);
                    sectionLines.Clear();
                }

                inSection = true;
                continue;
            }

            if (inSection && IsMediaInfoSectionHeader(line))
            {
                if (sectionLines.Any())
                {
                    yield return GetMediaInfoProperties(sectionLines);
                    sectionLines.Clear();
                }

                inSection = false;
                continue;
            }

            if (inSection)
            {
                sectionLines.Add(line);
            }
        }

        if (inSection && sectionLines.Any())
        {
            yield return GetMediaInfoProperties(sectionLines);
        }
    }

    private static bool IsMediaInfoSectionHeader(string line, string sectionName = null)
    {
        var match = Regex.Match(line.Trim(), @"^(?<name>General|Video|Audio|Text|Menu)(?:\s+#\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        if (!match.Success)
        {
            return false;
        }

        return sectionName == null || match.Groups["name"].Value.Equals(sectionName, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, string> GetMediaInfoProperties(IEnumerable<string> lines)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines)
        {
            var match = Regex.Match(line, @"^(?<key>[^:]{1,80})\s+:\s*(?<value>.*)$", RegexOptions.Compiled);

            if (!match.Success)
            {
                continue;
            }

            var key = match.Groups["key"].Value.Trim();
            var value = match.Groups["value"].Value.Trim();

            if (key.IsNotNullOrWhiteSpace() && value.IsNotNullOrWhiteSpace() && !properties.ContainsKey(key))
            {
                properties.Add(key, value);
            }
        }

        return properties;
    }

    private static string GetFirstValue(IReadOnlyDictionary<string, string> properties, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (properties.TryGetValue(key, out var value) && value.IsNotNullOrWhiteSpace())
            {
                return value;
            }
        }

        return null;
    }

    private static string GetMediaInfoAudioCodec(IReadOnlyDictionary<string, string> properties)
    {
        var format = GetFirstValue(properties, "Format");
        var commercialName = GetFirstValue(properties, "Commercial name");

        if (format.IsNotNullOrWhiteSpace() && format.StartsWithIgnoreCase("DTS-UHD"))
        {
            return JoinMediaPartsWithSeparator(" / ", format, commercialName);
        }

        if (format.IsNotNullOrWhiteSpace() && format.StartsWithIgnoreCase("AV3A"))
        {
            return JoinMediaPartsWithSeparator(" / ", commercialName, format);
        }

        return GetFirstValue(properties, "Commercial name", "Format", "Codec ID");
    }

    private static string FormatAudioSpecification(string codec, string channelSource, params string[] detailSources)
    {
        var channelSources = new[] { channelSource }
            .Concat(detailSources ?? Enumerable.Empty<string>())
            .ToArray();

        return JoinMediaParts(NormalizeAudioCodec(codec), ExtractObjectAudio(codec, channelSource, detailSources), ExtractAudioChannels(channelSources));
    }

    private static string NormalizeAudioCodec(string codec)
    {
        if (codec.IsNullOrWhiteSpace())
        {
            return null;
        }

        var normalized = codec.Trim();

        if (normalized.Contains("DTS-UHD", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        if (normalized.Contains("DTS:X", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("DTS-X", StringComparison.OrdinalIgnoreCase))
        {
            return normalized.Replace("DTS-X", "DTS:X", StringComparison.OrdinalIgnoreCase);
        }

        if (normalized.Contains("DTS-HD Master", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("DTS XLL", StringComparison.OrdinalIgnoreCase))
        {
            return "DTS-HD MA";
        }

        if (normalized.Contains("Dolby Digital Plus", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("E-AC-3", StringComparison.OrdinalIgnoreCase))
        {
            return "DDP";
        }

        if (normalized.Contains("Dolby TrueHD", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("TrueHD", StringComparison.OrdinalIgnoreCase))
        {
            return "TrueHD";
        }

        if (normalized.Contains("Dolby Digital", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("AC-3", StringComparison.OrdinalIgnoreCase))
        {
            return "DD";
        }

        if (normalized.StartsWith("DTS", StringComparison.OrdinalIgnoreCase))
        {
            return "DTS";
        }

        return normalized;
    }

    private static string ExtractAudioChannels(params string[] values)
    {
        if (values == null)
        {
            return null;
        }

        foreach (var value in values)
        {
            if (value.IsNullOrWhiteSpace())
            {
                continue;
            }

            var channelMatch = Regex.Match(value, @"(?<!\d)(?<channels>\d(?:\.\d){1,2})(?!\d)", RegexOptions.Compiled);

            if (channelMatch.Success)
            {
                return channelMatch.Groups["channels"].Value;
            }
        }

        foreach (var value in values)
        {
            if (value.IsNullOrWhiteSpace())
            {
                continue;
            }

            var channelMatch = Regex.Match(value, @"(?<channels>\d+)\s+channels?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

            if (!channelMatch.Success || !int.TryParse(channelMatch.Groups["channels"].Value, out var channels))
            {
                continue;
            }

            return channels switch
            {
                1 => "1.0",
                2 => "2.0",
                6 => "5.1",
                8 => "7.1",
                _ => $"{channels}ch"
            };
        }

        return null;
    }

    private static string ExtractObjectAudio(string codec, string channelSource, params string[] detailSources)
    {
        var sources = new[] { codec, channelSource }
            .Concat(detailSources ?? Enumerable.Empty<string>());

        return sources.Any(HasAtmos) ? "Atmos" : null;
    }

    private static bool HasAtmos(string value)
    {
        if (value.IsNullOrWhiteSpace())
        {
            return false;
        }

        return value.Contains("Atmos", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("JOC", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("Joint Object Coding", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeMediaLanguage(string language)
    {
        if (language.IsNullOrWhiteSpace())
        {
            return null;
        }

        var normalized = language.Trim();

        return normalized.ToLowerInvariant() switch
        {
            "eng" => "English",
            "en" => "English",
            "chi" => "Chinese",
            "zho" => "Chinese",
            "zh" => "Chinese",
            "jpn" => "Japanese",
            "ja" => "Japanese",
            "kor" => "Korean",
            "ko" => "Korean",
            _ => normalized
        };
    }

    private static IEnumerable<KeyValuePair<string, JsonElement>> FindMediaProperties(IDictionary<string, JsonElement> properties, Func<string, bool> predicate)
    {
        if (properties == null)
        {
            yield break;
        }

        foreach (var property in properties)
        {
            foreach (var result in FindMediaProperties(property.Key, property.Value, predicate))
            {
                yield return result;
            }
        }
    }

    private static IEnumerable<KeyValuePair<string, JsonElement>> FindMediaProperties(string name, JsonElement element, Func<string, bool> predicate)
    {
        if (predicate(name))
        {
            yield return new KeyValuePair<string, JsonElement>(name, element);
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    foreach (var result in FindMediaProperties(property.Name, property.Value, predicate))
                    {
                        yield return result;
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var result in FindMediaProperties(name, item, predicate))
                    {
                        yield return result;
                    }
                }

                break;
        }
    }

    private static void AddAudioInfo(ICollection<ReleaseAudioInfo> audioInfo, JsonElement element, string propertyName)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AddAudioInfo(audioInfo, item, propertyName);
                }

                break;
            case JsonValueKind.Object:
                if (TryParseAudioObject(element, out var parsedAudioInfo))
                {
                    AddAudioInfo(audioInfo, parsedAudioInfo);
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();

                        if (value.IsNotNullOrWhiteSpace() && !IsAudioDetailProperty(property.Name))
                        {
                            AddAudioInfo(audioInfo, new ReleaseAudioInfo
                            {
                                Language = property.Name,
                                Specification = value
                            });
                        }
                    }
                }

                break;
            case JsonValueKind.String:
                AddAudioText(audioInfo, element.GetString());
                break;
        }
    }

    private static bool TryParseAudioObject(JsonElement element, out ReleaseAudioInfo audioInfo)
    {
        var language = GetFirstStringProperty(element, "language", "lang", "audioLanguage", "audioLang", "locale");
        var explicitSpecification = GetFirstStringProperty(element, "specification", "spec", "audioSpecification");
        var codec = GetFirstStringProperty(element, "codec", "codecName", "codecId", "audioCodec", "format", "formatName", "encoding");
        var profile = GetFirstStringProperty(element, "profile", "formatProfile");
        var channels = GetFirstStringProperty(element, "channels", "channel", "channelLayout");
        var title = GetFirstStringProperty(element, "title", "name", "description");
        var objectAudio = ExtractObjectAudio(explicitSpecification, codec, profile, channels, title);
        var displayProfile = HasAtmos(profile) ? null : profile;
        var normalizedChannels = ExtractAudioChannels(channels) ?? channels;

        if (objectAudio.IsNotNullOrWhiteSpace() &&
            explicitSpecification.IsNotNullOrWhiteSpace() &&
            explicitSpecification.Contains(objectAudio, StringComparison.OrdinalIgnoreCase))
        {
            objectAudio = null;
        }

        var specification = explicitSpecification.IsNotNullOrWhiteSpace()
            ? JoinMediaParts(explicitSpecification, objectAudio)
            : JoinMediaParts(NormalizeAudioCodec(codec), objectAudio, displayProfile, normalizedChannels);

        if (language.IsNullOrWhiteSpace() && specification.IsNullOrWhiteSpace() && title.IsNotNullOrWhiteSpace())
        {
            audioInfo = ParseAudioText(title);
            return audioInfo.Language.IsNotNullOrWhiteSpace() || audioInfo.Specification.IsNotNullOrWhiteSpace();
        }

        if (specification.IsNotNullOrWhiteSpace() &&
            normalizedChannels.IsNotNullOrWhiteSpace() &&
            !specification.Contains(normalizedChannels, StringComparison.OrdinalIgnoreCase))
        {
            specification = JoinMediaParts(specification, normalizedChannels);
        }

        audioInfo = new ReleaseAudioInfo
        {
            Language = language,
            Specification = specification
        };

        return audioInfo.Language.IsNotNullOrWhiteSpace() || audioInfo.Specification.IsNotNullOrWhiteSpace();
    }

    private static void AddAudioText(ICollection<ReleaseAudioInfo> audioInfo, string value)
    {
        foreach (var part in SplitMediaValues(value, splitCommasWithColon: true))
        {
            AddAudioInfo(audioInfo, ParseAudioText(part));
        }
    }

    private static ReleaseAudioInfo ParseAudioText(string value)
    {
        var normalized = value?.Trim();

        if (normalized.IsNullOrWhiteSpace())
        {
            return new ReleaseAudioInfo();
        }

        var match = Regex.Match(normalized, @"^(?<language>[A-Za-z][A-Za-z\s()/.-]{1,40})\s*[:=-]\s*(?<specification>.+)$", RegexOptions.Compiled);

        if (!match.Success)
        {
            match = Regex.Match(normalized, @"^(?<language>English|Chinese|Mandarin|Cantonese|Japanese|Korean|French|German|Spanish|Italian|Russian|Thai|Vietnamese)\s+(?<specification>.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        if (match.Success)
        {
            return new ReleaseAudioInfo
            {
                Language = match.Groups["language"].Value.Trim(),
                Specification = match.Groups["specification"].Value.Trim()
            };
        }

        return new ReleaseAudioInfo
        {
            Language = normalized
        };
    }

    private static void AddAudioInfo(ICollection<ReleaseAudioInfo> audioInfo, ReleaseAudioInfo value)
    {
        if (value == null ||
            (value.Language.IsNullOrWhiteSpace() && value.Specification.IsNullOrWhiteSpace()))
        {
            return;
        }

        if (audioInfo.Any(x => string.Equals(x.Language, value.Language, StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(x.Specification, value.Specification, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        audioInfo.Add(value);
    }

    private static void AddSubtitleLanguages(ICollection<string> subtitleLanguages, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    AddSubtitleLanguages(subtitleLanguages, item);
                }

                break;
            case JsonValueKind.Object:
                var language = GetFirstStringProperty(element, "language", "lang", "subtitleLanguage", "subtitleLang", "locale", "name");

                if (language.IsNotNullOrWhiteSpace())
                {
                    AddDistinct(subtitleLanguages, language);
                    break;
                }

                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        AddDistinct(subtitleLanguages, IsSubtitleDetailProperty(property.Name) ? property.Value.GetString() : property.Name);
                    }
                }

                break;
            case JsonValueKind.String:
                foreach (var part in SplitMediaValues(element.GetString(), splitCommasWithColon: false))
                {
                    AddDistinct(subtitleLanguages, part);
                }

                break;
        }
    }

    private static string GetFirstStringProperty(JsonElement element, params string[] propertyNames)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var normalizedPropertyNames = propertyNames.Select(NormalizePropertyName).ToHashSet();

        foreach (var property in element.EnumerateObject())
        {
            if (normalizedPropertyNames.Contains(NormalizePropertyName(property.Name)))
            {
                return GetElementString(property.Value);
            }
        }

        return null;
    }

    private static string GetElementString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.ToString(),
            _ => null
        };
    }

    private static IEnumerable<string> SplitMediaValues(string value, bool splitCommasWithColon)
    {
        if (value.IsNullOrWhiteSpace())
        {
            return Enumerable.Empty<string>();
        }

        var separatorPattern = splitCommasWithColon
            ? @"[;|\r\n]+|,\s*(?=[^,]+:)"
            : @"[;,|\r\n]+";

        return Regex.Split(value, separatorPattern)
            .Select(x => x.Trim())
            .Where(x => x.IsNotNullOrWhiteSpace());
    }

    private static string JoinMediaParts(params string[] parts)
    {
        return string.Join(" ", parts
            .Where(x => x.IsNotNullOrWhiteSpace())
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string JoinMediaPartsWithSeparator(string separator, params string[] parts)
    {
        return string.Join(separator, parts
            .Where(x => x.IsNotNullOrWhiteSpace())
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static void AddDistinct(ICollection<string> values, string value)
    {
        value = value?.Trim();

        if (value.IsNullOrWhiteSpace() ||
            values.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        values.Add(value);
    }

    private static bool IsAudioProperty(string propertyName)
    {
        var normalized = NormalizePropertyName(propertyName);

        return normalized is "audio" or "audios" or "audioinfo" or "audioinfos" or "audiolist" or "audiolists" or "audiotrack" or "audiotracks";
    }

    private static bool IsAudioDetailProperty(string propertyName)
    {
        var normalized = NormalizePropertyName(propertyName);

        return normalized is "language" or "lang" or "audiolanguage" or "audiolang" or "locale" or "specification" or "spec" or "audiospecification" or "codec" or "codecname" or "codecid" or "audiocodec" or "format" or "formatname" or "encoding" or "profile" or "formatprofile" or "channels" or "channel" or "channellayout" or "title" or "name" or "description";
    }

    private static bool IsSubtitleProperty(string propertyName)
    {
        var normalized = NormalizePropertyName(propertyName);

        return normalized is "sub" or "subs" or "subtitle" or "subtitles" or "subtitleinfo" or "subtitleinfos" or "subtitlelist" or "subtitlelists";
    }

    private static bool IsSubtitleDetailProperty(string propertyName)
    {
        var normalized = NormalizePropertyName(propertyName);

        return normalized is "language" or "lang" or "subtitlelanguage" or "subtitlelang" or "locale" or "name";
    }

    private static string NormalizePropertyName(string propertyName)
    {
        return new string((propertyName ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
    }

    public Action<IDictionary<string, string>, DateTime?> CookiesUpdater { get; set; }
}

public class MTeamTpValidator : NoAuthSettingsValidator<MTeamTpSettings>
{
    public MTeamTpValidator()
    {
        RuleFor(c => c.ApiKey).NotEmpty();
    }
}

public class MTeamTpSettings : NoAuthTorrentBaseSettings
{
    private static readonly MTeamTpValidator Validator = new();

    [FieldDefinition(2, Label = "ApiKey", HelpText = "IndexerMTeamTpSettingsApiKeyHelpText", Privacy = PrivacyLevel.ApiKey)]
    public string ApiKey { get; set; }

    [FieldDefinition(3, Label = "IndexerSettingsFreeleechOnly", Type = FieldType.Checkbox, HelpText = "IndexerMTeamTpSettingsFreeleechOnlyHelpText")]
    public bool FreeleechOnly { get; set; }

    [FieldDefinition(4, Label = "IndexerMTeamTpSettingsMediaInfoEnrichmentLimit", Type = FieldType.Number, HelpText = "IndexerMTeamTpSettingsMediaInfoEnrichmentLimitHelpText", Advanced = true)]
    public int MediaInfoEnrichmentLimit { get; set; } = 100;

    public override NzbDroneValidationResult Validate()
    {
        return new NzbDroneValidationResult(Validator.Validate(this));
    }
}

internal enum MTeamTpRequestType
{
    Normal,
    Adult
}

internal class MTeamTpApiSearchQuery
{
    [JsonProperty(Required = Required.Always)]
    public MTeamTpRequestType Mode { get; set; }

    [JsonProperty(Required = Required.Always)]
    public IEnumerable<string> Categories { get; set; }

    public string Discount { get; set; }
    public string Imdb { get; set; }
    public string Keyword { get; set; }
    public int? PageNumber { get; set; }
    public int? PageSize { get; set; }
}

internal class MTeamTpApiResponse
{
    public MTeamTpApiData Data { get; set; }
    public string Message { get; set; }
}

internal class MTeamTpApiData
{
    [JsonPropertyName("data")]
    public IReadOnlyCollection<MTeamTpApiTorrent> Torrents { get; set; }
}

internal class MTeamTpApiTorrent
{
    public string Id { get; set; }
    public string Name { get; set; }

    [JsonPropertyName("smallDescr")]
    public string Description { get; set; }

    public string Category { get; set; }

    [JsonPropertyName("numfiles")]
    public string NumFiles { get; set; }

    public string Imdb { get; set; }
    public string Size { get; set; }
    [JsonPropertyName("mediainfo")]
    public string MediaInfo { get; set; }
    public MTeamTpApiReleaseStatus Status { get; set; }

    [System.Text.Json.Serialization.JsonExtensionData]
    public IDictionary<string, JsonElement> AdditionalProperties { get; set; }
}

internal class MTeamTpApiReleaseStatus
{
    public string CreatedDate { get; set; }
    public string Discount { get; set; }
    public string TimesCompleted { get; set; }
    public string Seeders { get; set; }
    public string Leechers { get; set; }
}

internal class MTeamTpApiDownloadTokenResponse
{
    public string Data { get; set; }
}

internal class MTeamTpApiMediaInfoResponse
{
    public string Data { get; set; }
    public string Message { get; set; }
}

internal class MTeamTpApiDetailResponse
{
    public MTeamTpApiTorrent Data { get; set; }
    public string Message { get; set; }
}

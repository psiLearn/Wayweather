namespace WeatherApi

open System
open Microsoft.Extensions.Options

/// Bound from WeatherApi; credentials can be supplied through environment variables.
[<AllowNullLiteral>]
type WeatherApiOptions() =
    member val MaxVertices = 10000 with get, set
    member val MaxSamples = 200 with get, set
    member val ForecastHorizonDays = 14 with get, set
    member val MaxSampleDistanceKm = 1.0 with get, set
    member val MaxSampleIntervalMinutes = 15.0 with get, set
    member val ElevationBaseUrl = "https://api.open-meteo.com/v1/elevation" with get, set
    member val ForecastBaseUrl = "https://api.open-meteo.com/v1/forecast" with get, set
    member val WeatherModel = "gfs_global" with get, set
    member val WeatherService = "OpenMeteo" with get, set
    member val EcmwfFallbackEnabled = true with get, set
    member val EcmwfVerticalFallbackEnabled = true with get, set
    member val EcmwfOpenDataBaseUrl = "https://data.ecmwf.int/ecpds/home/opendata" with get, set
    member val NoaaGfsEnabled = true with get, set
    member val NoaaGfsFilterUrl = "https://nomads.ncep.noaa.gov/cgi-bin/filter_gfs_0p25.pl" with get, set
    member val NoaaGfsCacheEntries = 256 with get, set
    member val DwdIconFallbackEnabled = true with get, set
    member val ApiKey = "" with get, set
    member val ElevationBatchSize = 100 with get, set
    member val ForecastBatchSize = 2 with get, set
    member val RequestTimeoutSeconds = 30 with get, set
    member val MaxConcurrency = 4 with get, set
    member val MaxRequestBodyBytes = 1048576 with get, set
    member val MaxProviderResponseBytes = 4194304 with get, set
    member val MaxRequestsPerMinute = 60 with get, set
    member val MaxRetryAttempts = 2 with get, set
    member val ElevationCacheMinutes = 1440 with get, set
    member val ForecastCacheMinutes = 30 with get, set
    member val ResultTtlMinutes = 60 with get, set
    member val MaxStoredResults = 1000 with get, set

module Configuration =
    // CancelAfter supports at most UInt32.MaxValue - 1 milliseconds.
    let maxRequestTimeoutSeconds = 4294967
    let validRequestTimeout seconds = seconds >= 1 && seconds <= maxRequestTimeoutSeconds
    let private positive value = Double.IsFinite value && value > 0.0
    let private httpsUrl value =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, uri -> uri.Scheme = Uri.UriSchemeHttps && String.IsNullOrEmpty uri.UserInfo
        | _ -> false
    let private httpsRootUrl value =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, uri ->
            uri.Scheme = Uri.UriSchemeHttps
            && String.IsNullOrEmpty uri.UserInfo
            && String.IsNullOrEmpty uri.Query
            && String.IsNullOrEmpty uri.Fragment
        | _ -> false

    let validate (options: WeatherApiOptions) =
        [
            "MaxVertices", options.MaxVertices >= 2, "must be at least 2."
            "MaxSamples", options.MaxSamples >= 2, "must be at least 2."
            "ForecastHorizonDays", options.ForecastHorizonDays >= 9 && options.ForecastHorizonDays <= 14, "must be between 9 and 14."
            "MaxSampleDistanceKm", positive options.MaxSampleDistanceKm, "must be positive and finite."
            "MaxSampleIntervalMinutes", positive options.MaxSampleIntervalMinutes, "must be positive and finite."
            "ElevationBaseUrl", httpsUrl options.ElevationBaseUrl, "must be an absolute HTTPS URL without user credentials."
            "ForecastBaseUrl", httpsUrl options.ForecastBaseUrl, "must be an absolute HTTPS URL without user credentials."
            "WeatherService", Set.contains options.WeatherService (set ["OpenMeteo"; "EcmwfOpenData"]), "must be OpenMeteo or EcmwfOpenData."
            "EcmwfOpenDataBaseUrl", httpsRootUrl options.EcmwfOpenDataBaseUrl, "must be an absolute HTTPS root URL without query, fragment, or embedded user credentials."
            "NoaaGfsFilterUrl", httpsUrl options.NoaaGfsFilterUrl, "must be an absolute HTTPS URL without user credentials."
            "NoaaGfsCacheEntries", options.NoaaGfsCacheEntries > 0 && options.NoaaGfsCacheEntries <= 512, "must be between 1 and 512."
            "WeatherModel", not (String.IsNullOrWhiteSpace options.WeatherModel), "must not be empty."
            "ElevationBatchSize", options.ElevationBatchSize > 0 && options.ElevationBatchSize <= 100, "must be between 1 and 100."
            "ForecastBatchSize", options.ForecastBatchSize > 0, "must be positive."
            "MaxConcurrency", options.MaxConcurrency > 0, "must be positive."
            "MaxRequestBodyBytes", options.MaxRequestBodyBytes > 0 && options.MaxRequestBodyBytes <= 16 * 1024 * 1024, "must be between 1 and 16 MiB."
            "MaxProviderResponseBytes", options.MaxProviderResponseBytes > 0 && options.MaxProviderResponseBytes <= 64 * 1024 * 1024, "must be between 1 and 64 MiB."
            "MaxRequestsPerMinute", options.MaxRequestsPerMinute > 0, "must be positive."
            "MaxRetryAttempts", options.MaxRetryAttempts >= 0 && options.MaxRetryAttempts <= 10, "must be between 0 and 10."
            "RequestTimeoutSeconds", validRequestTimeout options.RequestTimeoutSeconds, $"must be between 1 and {maxRequestTimeoutSeconds}."
            "ElevationCacheMinutes", options.ElevationCacheMinutes > 0, "must be positive."
            "ForecastCacheMinutes", options.ForecastCacheMinutes > 0, "must be positive."
            "ResultTtlMinutes", options.ResultTtlMinutes > 0, "must be positive."
            "MaxStoredResults", options.MaxStoredResults > 0, "must be positive."
        ]
        |> List.choose (fun (field, valid, message) ->
            if valid then None else Some $"WeatherApi:{field} {message}")

    let isValid options = validate options |> List.isEmpty

type WeatherApiOptionsValidator() =
    interface IValidateOptions<WeatherApiOptions> with
        member _.Validate(_, options) =
            match Configuration.validate options with
            | [] -> ValidateOptionsResult.Success
            | failures -> ValidateOptionsResult.Fail(failures)

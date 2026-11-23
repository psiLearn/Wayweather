module App

open System
open Elmish
open Elmish.React
open Fable.Core
open Browser.Types
open Feliz
open WeatherApp.Client

let private forecastSampleCount = 91

type ForecastResult = {
    Id: string
    TotalDistanceKm: float
    DurationSeconds: float
    Provider: string
    Model: string
    Attribution: string array
    ResultUrl: string
    MeteogramUrl: string
    StartMeteogramUrl: string
    DestinationMeteogramUrl: string
}

type private PointMeteogram = {
    Title: string
    ViewerId: string
    ButtonLabel: string
    Url: string
    AltText: string
}

type TimeMode = BrowserLocal | Utc
type ForecastState = Editing | Submitting | Ready of ForecastResult | Failed of string

type Model = {
    Positions: Position list
    DepartureLocal: string
    TimeMode: TimeMode
    LocalOffsetMinutes: int
    TimeZoneName: string
    Speed: string
    IncludeVerticalProfile: bool
    State: ForecastState
    Theme: string
    MapNotice: string option
    FitRouteVersion: int
}

type Msg =
    | AddPoint of Position
    | UndoPoint
    | ReverseRoute
    | ClearRoute
    | DepartureChanged of string
    | TimeModeChanged of TimeMode
    | SpeedChanged of string
    | VerticalProfileChanged of bool
    | Submit
    | ForecastReceived of ForecastResult
    | ForecastImageFailed
    | ForecastFailed of exn
    | ThemeToggled
    | RouteImported of Position list
    | RouteImportFailed of string
    | ImportRouteFile of HTMLInputElement
    | SaveRoute
    | LocateMe
    | LocationCentered
    | LocationFailed of string

module BrowserInterop =
    [<Import("suggestedLocalDateTime", "./browser.js")>]
    let suggestedLocalDateTime () : string = jsNative

    [<Import("localUtcOffsetMinutes", "./browser.js")>]
    let localUtcOffsetMinutes (dateTime: string) : int = jsNative

    [<Import("timeZoneName", "./browser.js")>]
    let timeZoneName () : string = jsNative

    [<Import("initializeTheme", "./browser.js")>]
    let initializeTheme () : string = jsNative

    [<Import("setTheme", "./browser.js")>]
    let setTheme (theme: string) : unit = jsNative

    [<Import("apiBaseUrl", "./browser.js")>]
    let apiBaseUrl () : string = jsNative

    [<Import("toggleFullscreen", "./browser.js")>]
    let toggleFullscreen (elementId: string) : JS.Promise<unit> = jsNative

    [<Import("createForecast", "./api.js")>]
    let createForecast
        (baseUrl: string)
        (coordinates: float array array)
        (departureTime: string)
        (averageSpeedKmh: float)
        (includeVerticalProfile: bool)
        (sampleCount: int)
        : JS.Promise<ForecastResult> = jsNative

    [<Import("importRouteFile", "./routeFiles.js")>]
    let importRouteFile (input: HTMLInputElement) : JS.Promise<float array array> = jsNative

    [<Import("saveGeoJsonRoute", "./routeFiles.js")>]
    let saveGeoJsonRoute (coordinates: float array array) : unit = jsNative

let private initialModel () =
    let departure = BrowserInterop.suggestedLocalDateTime ()
    {
        Positions = []
        DepartureLocal = departure
        TimeMode = BrowserLocal
        LocalOffsetMinutes = BrowserInterop.localUtcOffsetMinutes departure
        TimeZoneName = BrowserInterop.timeZoneName ()
        Speed = "5"
        IncludeVerticalProfile = true
        State = Editing
        Theme = BrowserInterop.initializeTheme ()
        MapNotice = None
        FitRouteVersion = 0
    }, Cmd.none

let update message model =
    match message with
    | ForecastReceived result -> { model with State = Ready result }, Cmd.none
    | ForecastImageFailed ->
        { model with State = Failed "The meteogram could not be loaded; the forecast may have expired. Submit again to create a fresh forecast." }, Cmd.none
    | ForecastFailed error -> { model with State = Failed error.Message }, Cmd.none
    | ThemeToggled ->
        let theme =
            match model.Theme with
            | "dark" -> "light"
            | _ -> "dark"
        BrowserInterop.setTheme theme
        { model with Theme = theme }, Cmd.none
    | RouteImported positions ->
        { model with Positions = positions; State = Editing; MapNotice = None; FitRouteVersion = model.FitRouteVersion + 1 }, Cmd.none
    | RouteImportFailed message -> { model with State = Failed message }, Cmd.none
    | ImportRouteFile input ->
        let command =
            Cmd.OfPromise.either
                (fun file -> BrowserInterop.importRouteFile file)
                input
                (fun coordinates -> coordinates |> Array.map (fun point -> { Longitude = point[0]; Latitude = point[1] }) |> Array.toList |> RouteImported)
                (fun error -> RouteImportFailed error.Message)
        model, command
    | SaveRoute ->
        BrowserInterop.saveGeoJsonRoute (Planner.geoJsonCoordinates model.Positions)
        model, Cmd.none
    | LocateMe ->
        let command =
            Cmd.OfAsync.either MapView.locateMap () (fun () -> LocationCentered) (fun error -> LocationFailed error.Message)
        { model with MapNotice = Some "Finding your current position…" }, command
    | LocationCentered -> { model with MapNotice = Some "Map centered on your current position." }, Cmd.none
    | LocationFailed message -> { model with MapNotice = Some message }, Cmd.none
    | _ when model.State = Submitting -> model, Cmd.none
    | AddPoint point -> { model with Positions = model.Positions @ [point]; State = Editing; MapNotice = None }, Cmd.none
    | UndoPoint ->
        let positions = Planner.removeLastPoint model.Positions
        { model with Positions = positions; State = Editing; MapNotice = None }, Cmd.none
    | ReverseRoute -> { model with Positions = Planner.reverseRoute model.Positions; State = Editing; MapNotice = None }, Cmd.none
    | ClearRoute -> { model with Positions = []; State = Editing; MapNotice = None }, Cmd.none
    | DepartureChanged value ->
        let offset =
            match model.TimeMode with
            | BrowserLocal -> BrowserInterop.localUtcOffsetMinutes value
            | Utc -> 0
        { model with DepartureLocal = value; LocalOffsetMinutes = offset; State = Editing }, Cmd.none
    | TimeModeChanged mode ->
        let offset =
            match mode with
            | BrowserLocal -> BrowserInterop.localUtcOffsetMinutes model.DepartureLocal
            | Utc -> 0
        { model with TimeMode = mode; LocalOffsetMinutes = offset; State = Editing }, Cmd.none
    | SpeedChanged value -> { model with Speed = value; State = Editing }, Cmd.none
    | VerticalProfileChanged value -> { model with IncludeVerticalProfile = value; State = Editing }, Cmd.none
    | Submit ->
        match Planner.validateRoute model.Positions, Planner.trySpeed model.Speed, Planner.toUtcIso model.DepartureLocal model.LocalOffsetMinutes with
        | [], Ok speed, Ok departure ->
            let command =
                Cmd.OfPromise.either
                    (fun () ->
                        BrowserInterop.createForecast
                            (BrowserInterop.apiBaseUrl ())
                            (Planner.geoJsonCoordinates model.Positions)
                            departure
                            speed
                            model.IncludeVerticalProfile
                            forecastSampleCount)
                    ()
                    ForecastReceived
                    ForecastFailed
            { model with State = Submitting }, command
        | routeErrors, speed, departure ->
            let errors =
                routeErrors
                @ (match speed with Error error -> [error] | Ok _ -> [])
                @ (match departure with Error error -> [error] | Ok _ -> [])
            { model with State = Failed(String.concat " " errors) }, Cmd.none

let private text (className: string) (value: string) = Html.p [ prop.className className; prop.text value ]
let private div (className: string) (children: ReactElement list) = Html.div [ prop.className className; prop.children children ]
let private identifiedDiv (id: string) (className: string) (children: ReactElement list) =
    Html.div [ prop.id id; prop.className className; prop.children children ]
let private span (className: string) (value: string) = Html.span [ prop.className className; prop.text value ]

let private attributionUrl source =
    match source with
    | "Open-Meteo" -> Some "https://open-meteo.com/"
    | "Copernicus DEM" -> Some "https://dataspace.copernicus.eu/explore-data/data-collections/copernicus-contributing-missions/collections-description/COP-DEM"
    | "ECMWF Open Data"
    | "IFS" -> Some "https://www.ecmwf.int/en/forecasts/datasets/open-data-0"
    | "NOAA GFS"
    | "GEFS precipitation probability" -> Some "https://nomads.ncep.noaa.gov/"
    | "DWD ICON Seamless" -> Some "https://open-meteo.com/en/docs/dwd-api"
    | "CC-BY-4.0" -> Some "https://creativecommons.org/licenses/by/4.0/"
    | _ -> None

let private attributionLink (source: string) =
    match attributionUrl source with
    | Some url -> Html.a [ prop.href url; prop.target "_blank"; prop.rel "noopener noreferrer"; prop.text source ]
    | None -> Html.span [ prop.text source ]

let private formatOffset minutes =
    let sign = if minutes < 0 then "−" else "+"
    let absolute = abs minutes
    sprintf "%s%02d:%02d" sign (absolute / 60) (absolute % 60)

let private formatDuration seconds =
    let totalMinutes = max 0 (int (seconds / 60.0))
    sprintf "%dh %02dm" (totalMinutes / 60) (totalMinutes % 60)

let private validationErrors (model: Model) =
    let speedErrors = match Planner.trySpeed model.Speed with Error error -> [error] | Ok _ -> []
    let departureErrors = match Planner.toUtcIso model.DepartureLocal model.LocalOffsetMinutes with Error error -> [error] | Ok _ -> []
    Planner.validateRoute model.Positions @ speedErrors @ departureErrors

[<ReactComponent>]
let private RouteMap (positions: Position list) (isSubmitting: bool) (fitRouteVersion: int) (dispatch: Msg -> unit) =
    React.useEffectOnce(fun () ->
        MapView.mountMap(fun latitude longitude -> dispatch (AddPoint { Latitude = latitude; Longitude = longitude })))
    React.useEffect(
        (fun () -> MapView.updateRoute (Planner.geoJsonCoordinates positions)),
        [| box positions |]
    )
    React.useEffect(
        (fun () -> MapView.fitRoute (Planner.geoJsonCoordinates positions)),
        [| box fitRouteVersion |]
    )
    Html.div [
        prop.id "route-map"
        prop.className (if isSubmitting then "route-map is-disabled" else "route-map")
        prop.ariaLabel "Route map. Focus and press Enter to add a point at the map center."
        prop.ariaDisabled isSubmitting
    ]

let private forecastPanel state dispatch =
    match state with
    | Editing -> Html.none
    | Submitting -> Html.div [ prop.className "status-message"; prop.role "status"; prop.text "Requesting route forecast…" ]
    | Failed message -> Html.div [ prop.className "error-message"; prop.role "alert"; prop.text message ]
    | Ready forecast ->
        Html.section [
            prop.className "forecast-card"
            prop.ariaLabel "Route forecast result"
            prop.children [
                div "forecast-heading" [
                    div "" [ text "eyebrow" "FORECAST READY"; Html.h2 [ prop.text "Weather along your route" ] ]
                    Html.a [ prop.href forecast.ResultUrl; prop.className "json-link"; prop.text "View JSON ↗" ]
                ]
                div "forecast-stats" [
                    div "" [ span "" "DISTANCE"; Html.strong [ prop.text $"{forecast.TotalDistanceKm:F1} km" ] ]
                    div "" [ span "" "ESTIMATED TIME"; Html.strong [ prop.text (formatDuration forecast.DurationSeconds) ] ]
                    div "" [ span "" "MODEL"; Html.strong [ prop.text forecast.Model ] ]
                ]
                Html.p [
                    prop.className "attribution"
                    prop.children [
                        Html.text $"Weather: {forecast.Provider}"
                        if forecast.Attribution.Length > 0 then Html.text " · "
                        for index, source in forecast.Attribution |> Array.indexed do
                            if index > 0 then Html.text ", "
                            attributionLink source
                    ]
                ]
                identifiedDiv "meteogram-viewer" "meteogram-viewer" [
                    Html.button [
                        prop.type' "button"
                        prop.className "text-button fullscreen-button chart-fullscreen-button"
                        prop.ariaLabel "Toggle meteogram fullscreen"
                        prop.onClick (fun _ -> BrowserInterop.toggleFullscreen "meteogram-viewer" |> ignore)
                        prop.text "⛶ Meteogram"
                    ]
                    Html.img [
                        prop.src forecast.MeteogramUrl
                        prop.alt "Meteogram showing temperature, precipitation, wind and terrain along the route"
                        prop.className "meteogram route-meteogram"
                        prop.custom("onError", (fun _ -> dispatch ForecastImageFailed))
                    ]
                ]
                Html.div [
                    prop.className "point-meteograms"
                    prop.children [
                        for point in [
                            { Title = "Start location"
                              ViewerId = "start-meteogram-viewer"
                              ButtonLabel = "Toggle start meteogram fullscreen"
                              Url = forecast.StartMeteogramUrl
                              AltText = "Nine-day weather forecast at the route start" }
                            { Title = "Destination"
                              ViewerId = "destination-meteogram-viewer"
                              ButtonLabel = "Toggle destination meteogram fullscreen"
                              Url = forecast.DestinationMeteogramUrl
                              AltText = "Nine-day weather forecast at the destination, with estimated arrival time marked" }
                        ] do
                            Html.section [
                                prop.id point.ViewerId
                                prop.className "point-meteogram-card point-meteogram-viewer meteogram-viewer"
                                prop.children [
                                    Html.button [
                                        prop.type' "button"
                                        prop.className "text-button fullscreen-button chart-fullscreen-button"
                                        prop.ariaLabel point.ButtonLabel
                                        prop.onClick (fun _ -> BrowserInterop.toggleFullscreen point.ViewerId |> ignore)
                                        prop.text "⛶ Fullscreen"
                                    ]
                                    Html.h3 [ prop.text point.Title ]
                                    Html.img [
                                        prop.src point.Url
                                        prop.alt point.AltText
                                        prop.className "meteogram point-meteogram"
                                        prop.custom("onError", (fun _ -> dispatch ForecastImageFailed))
                                    ]
                                ]
                            ]
                    ]
                ]
            ]
        ]

let private view (model: Model) dispatch =
    let isSubmitting = model.State = Submitting
    let errors = validationErrors model
    let themeToggleLabel, themeToggleText =
        match model.Theme with
        | "dark" -> "Switch to light theme", "☀ Light"
        | _ -> "Switch to dark theme", "☾ Dark"
    let timeModeValue =
        match model.TimeMode with
        | BrowserLocal -> "local"
        | Utc -> "utc"
    let submitLabel =
        match model.State with
        | Submitting -> "Preparing…"
        | Failed _ -> "Retry forecast"
        | _ -> "Get route forecast"
    Html.div [
        prop.className "app-shell"
        prop.children [
            Html.header [
                prop.className "topbar"
                prop.children [
                    Html.a [
                        prop.className "brand"
                        prop.href "/"
                        prop.children [ span "brand-mark" "↗"; Html.span [ prop.text "Wayweather" ] ]
                    ]
                    div "topbar-right" [
                        span "topbar-caption" "PLAN YOUR JOURNEY"
                        Html.button [
                            prop.type' "button"
                            prop.className "theme-toggle"
                            prop.ariaLabel themeToggleLabel
                            prop.onClick (fun _ -> dispatch ThemeToggled)
                            prop.text themeToggleText
                        ]
                    ]
                ]
            ]
            Html.main [
                prop.className "main-layout"
                prop.children [
                    Html.section [
                        prop.className "planner-column"
                        prop.children [
                            div "intro" [
                                text "eyebrow" "ROUTE WEATHER PLANNER"
                                Html.h1 [
                                    prop.children [
                                        Html.text "See the weather"
                                        Html.br []
                                        Html.span [ prop.className "heading-accent"; prop.text "along the way." ]
                                    ]
                                ]
                                text "intro-copy" "Draw your route, set when you leave and how fast you travel. Get a weather timeline for the journey."
                            ]
                            identifiedDiv "map-card" "map-card" [
                                div "map-toolbar" [
                                    div "map-title" [
                                        span "map-pin" "⌖"
                                        div "" [ Html.strong [ prop.text "Draw your route" ]; span "" "Click the map to add points" ]
                                    ]
                                    div "map-actions" [
                                        Html.button [
                                            prop.type' "button"
                                            prop.className "text-button map-action location-button"
                                            prop.ariaLabel "Center map on my current position"
                                            prop.disabled isSubmitting
                                            prop.onClick (fun _ -> dispatch LocateMe)
                                            prop.children [
                                                Html.span [prop.className "map-action-symbol location-symbol"; prop.ariaHidden true; prop.text "◎"]
                                                Html.span [prop.className "map-action-label"; prop.text "My location"]
                                            ]
                                        ]
                                        Html.label [
                                            prop.className "route-import-label"
                                            prop.htmlFor "route-file"
                                            prop.children [
                                                Html.span [
                                                    prop.className "text-button map-action"
                                                    prop.children [
                                                        Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "⇧"]
                                                        Html.span [prop.className "map-action-label"; prop.text "Import"]
                                                    ]
                                                ]
                                                Html.input [
                                                    prop.id "route-file"
                                                    prop.type' "file"
                                                    prop.accept ".gpx,.geojson,.json,application/gpx+xml,application/geo+json,application/json"
                                                    prop.className "route-file-input"
                                                    prop.ariaLabel "Import route file"
                                                    prop.disabled isSubmitting
                                                    prop.custom("onChange", (fun (event: Browser.Types.Event) -> dispatch (ImportRouteFile (event.target :?> HTMLInputElement))))
                                                ]
                                            ]
                                        ]
                                        Html.button [ prop.type' "button"; prop.className "text-button map-action"; prop.ariaLabel "Save"; prop.disabled (isSubmitting || model.Positions.Length < 2); prop.onClick (fun _ -> dispatch SaveRoute); prop.children [Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "↓"]; Html.span [prop.className "map-action-label"; prop.text "Save"]] ]
                                        Html.button [ prop.type' "button"; prop.className "text-button map-action"; prop.ariaLabel "Undo"; prop.disabled (isSubmitting || model.Positions.IsEmpty); prop.onClick (fun _ -> dispatch UndoPoint); prop.children [Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "↶"]; Html.span [prop.className "map-action-label"; prop.text "Undo"]] ]
                                        Html.button [ prop.type' "button"; prop.className "text-button map-action"; prop.ariaLabel "Reverse route direction"; prop.disabled (isSubmitting || model.Positions.Length < 2); prop.onClick (fun _ -> dispatch ReverseRoute); prop.children [Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "⇄"]; Html.span [prop.className "map-action-label"; prop.text "Reverse"]] ]
                                        Html.button [ prop.type' "button"; prop.className "text-button map-action"; prop.ariaLabel "Fit route on map"; prop.disabled (isSubmitting || model.Positions.Length < 2); prop.onClick (fun _ -> MapView.fitRoute (Planner.geoJsonCoordinates model.Positions)); prop.children [Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "⤢"]; Html.span [prop.className "map-action-label"; prop.text "Fit route"]] ]
                                        Html.button [ prop.type' "button"; prop.className "text-button map-action danger-button"; prop.ariaLabel "Clear"; prop.disabled (isSubmitting || model.Positions.IsEmpty); prop.onClick (fun _ -> dispatch ClearRoute); prop.children [Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "×"]; Html.span [prop.className "map-action-label"; prop.text "Clear"]] ]
                                        Html.button [ prop.type' "button"; prop.className "text-button map-action fullscreen-button"; prop.ariaLabel "Toggle map fullscreen"; prop.onClick (fun _ -> BrowserInterop.toggleFullscreen "map-card" |> ignore); prop.children [Html.span [prop.className "map-action-symbol"; prop.ariaHidden true; prop.text "⛶"]; Html.span [prop.className "map-action-label"; prop.text "Map"]] ]
                                    ]
                                ]
                                RouteMap model.Positions isSubmitting model.FitRouteVersion dispatch
                                if model.Positions.Length >= 2 then
                                    div "route-length" [
                                        span "route-length-label" "ROUTE LENGTH"
                                        Html.strong [ prop.text (sprintf "%.2f km" (Planner.routeLengthKm model.Positions)) ]
                                        span "route-point-count" (sprintf "%d points · %d forecast samples" model.Positions.Length forecastSampleCount)
                                    ]
                                Html.p [
                                    prop.className "map-hint"
                                    prop.role "status"
                                    prop.ariaLive.polite
                                    prop.text (
                                        match model.MapNotice with
                                        | Some notice -> notice
                                        | None when isSubmitting -> "Forecast request in progress."
                                        | None when model.Positions.IsEmpty -> "Click the map to add your first point, or focus it and press Enter to add its center. Add at least two points to create a route."
                                        | None -> $"{model.Positions.Length} route point(s), in travel order. Use Reverse to swap travel direction. Focus the map and press Enter to add its center."
                                    )
                                ]
                                Html.ol [
                                    prop.className "visually-hidden"
                                    prop.ariaLabel "Route points in travel order"
                                    prop.ariaLive.polite
                                    prop.children (model.Positions |> List.mapi (fun index point -> Html.li [ prop.key index; prop.text $"{point.Latitude:F5}, {point.Longitude:F5}" ]))
                                ]
                            ]
                            Html.p [
                                prop.className "route-note"
                                prop.children [ Html.span [ prop.text "ⓘ" ]; Html.text " The drawn line is used as provided; it is not snapped to roads or trails." ]
                            ]
                            div "settings-card" [
                                div "section-heading" [
                                    span "section-index" "01"
                                    div "" [ Html.h2 [ prop.text "Journey details" ]; span "section-caption" "Set your departure and pace" ]
                                ]
                                div "field-grid" [
                                    Html.label [
                                        prop.className "field"
                                        prop.htmlFor "departure-time"
                                        prop.children [
                                            span "" "Departure date & time"
                                            Html.input [
                                                prop.id "departure-time"
                                                prop.type' "datetime-local"
                                                prop.value model.DepartureLocal
                                                prop.required true
                                                prop.disabled isSubmitting
                                                prop.onChange (DepartureChanged >> dispatch)
                                            ]
                                        ]
                                    ]
                                    Html.label [
                                        prop.className "field"
                                        prop.htmlFor "time-zone"
                                        prop.children [
                                            span "" "Time zone"
                                            Html.select [
                                                prop.id "time-zone"
                                                prop.value timeModeValue
                                                prop.disabled isSubmitting
                                                prop.onChange (fun (value: string) ->
                                                    let mode =
                                                        match value with
                                                        | "utc" -> Utc
                                                        | _ -> BrowserLocal
                                                    dispatch (TimeModeChanged mode))
                                                prop.children [
                                                    Html.option [ prop.value "local"; prop.text $"{model.TimeZoneName} (UTC{formatOffset model.LocalOffsetMinutes})" ]
                                                    Html.option [ prop.value "utc"; prop.text "UTC" ]
                                                ]
                                            ]
                                        ]
                                    ]
                                    Html.label [
                                        prop.className "field"
                                        prop.htmlFor "average-speed"
                                        prop.children [
                                            span "" "Average speed"
                                            div "input-with-unit" [
                                                Html.input [
                                                    prop.id "average-speed"
                                                    prop.type' "number"
                                                    prop.min Planner.minimumSpeedKmh
                                                    prop.max Planner.maximumSpeedKmh
                                                    prop.step 0.1
                                                    prop.value model.Speed
                                                    prop.required true
                                                    prop.disabled isSubmitting
                                                    prop.onChange (SpeedChanged >> dispatch)
                                                ]
                                                span "" "km/h"
                                            ]
                                        ]
                                    ]
                                ]
                                Html.label [
                                    prop.className "checkbox-field"
                                    prop.children [
                                        Html.input [ prop.type' "checkbox"; prop.isChecked model.IncludeVerticalProfile; prop.disabled isSubmitting; prop.onChange (VerticalProfileChanged >> dispatch) ]
                                        Html.span [
                                            prop.children [
                                                Html.strong [ prop.text "Include atmospheric profile" ]
                                                Html.small [ prop.text "Add the 3D temperature cross-section where available" ]
                                            ]
                                        ]
                                    ]
                                ]
                                div "submit-row" [
                                    Html.div [
                                        prop.children [
                                            text "speed-note" "Travel time assumes a constant speed throughout."
                                            if not errors.IsEmpty then
                                                Html.p [ prop.className "validation-summary"; prop.role "status"; prop.text (String.concat " " errors) ]
                                        ]
                                    ]
                                    Html.button [
                                        prop.type' "button"
                                        prop.className "submit-button"
                                        prop.disabled (isSubmitting || not errors.IsEmpty)
                                        prop.onClick (fun _ -> dispatch Submit)
                                        prop.children [
                                            Html.span [ prop.text submitLabel ]
                                            span "button-arrow" "→"
                                        ]
                                    ]
                                ]
                            ]
                            forecastPanel model.State dispatch
                        ]
                    ]
                    Html.aside [
                        prop.className "side-note"
                        prop.children [
                            div "side-icon" [ Html.text "◷" ]
                            text "eyebrow" "A FORECAST THAT MOVES WITH YOU"
                            Html.h2 [ prop.text "Every point has a time." ]
                            text "" "Weather is matched to each location using your estimated arrival time, so the forecast follows your journey."
                            div "side-divider" [
                                div "" [ span "timeline-dot" ""; Html.text "Departure" ]
                                div "" [ span "timeline-dot timeline-dot-muted" ""; Html.text "Along the route" ]
                                div "" [ span "timeline-dot timeline-dot-end" ""; Html.text "Arrival" ]
                            ]
                        ]
                    ]
                ]
            ]
            Html.footer [
                prop.children [
                    span "" "WAYWEATHER"
                    span "" "Weather providers are credited with each forecast · Map © OpenStreetMap contributors"
                ]
            ]
        ]
    ]

Program.mkProgram initialModel update view
|> Program.withReactSynchronous "root"
|> Program.run

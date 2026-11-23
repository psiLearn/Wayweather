module WeatherApi.MeteogramTests

open System
open System.Xml.Linq
open Xunit
open WeatherApi.Domain

let private departure = DateTimeOffset(2026, 10, 20, 21, 0, 0, TimeSpan.Zero)

let private sample index : ForecastSample =
    {
        RouteSample = {
            Position = { Latitude = 52.52 + float index * 0.001; Longitude = 13.405 + float index * 0.001 }
            Distance = float index * 0.5<km>
            ArrivalUtc = departure.AddMinutes(float index * 15.0)
            TerrainElevation = Some(float (10 + index) * 1.0<m>)
        }
        Surface = {
            TemperatureC = Some(float (5 + index))
            ApparentTemperatureC = Some(float (4 + index))
            PrecipitationMm = Some 1.2
            SnowfallWaterEquivalentMm = None
            PrecipitationProbabilityPercent = Some(float (25 + index * 10))
            PrecipitationIntervalStartUtc = Some departure
            PrecipitationIntervalEndUtc = Some(departure.AddHours 1.0)
            WindSpeed = Some(float (2 + index) * 1.0<m/s>)
            WindDirectionDegrees = Some 180.0
            WindGusts = Some(float (4 + index) * 1.0<m/s>)
            WeatherCode = Some 3
        }
        VerticalProfile = None
        QualityFlags = []
    }

let private forecast samples : Forecast =
    {
        Id = Guid.NewGuid()
        Distance = 1.0<km>
        Duration = 1800.0<s>
        Samples = samples
        StartPointForecast = { Position = { Latitude = 52.52; Longitude = 13.405 }; StartUtc = departure; EndUtc = departure.AddDays 9.0; Samples = samples; ArrivalUtc = None }
        DestinationPointForecast = { Position = { Latitude = 52.522; Longitude = 13.407 }; StartUtc = departure; EndUtc = departure.AddDays 9.0; Samples = samples; ArrivalUtc = Some(departure.AddHours 1.0) }
        Metadata = {
            Provider = "provider <unsafe>"
            Model = "model & run"
            RetrievedAtUtc = departure
            ModelRunUtc = None
            ElevationSource = "DEM source"
            HeightReference = "EGM2008"
            VerticalProfileHeightReference = None
            Attribution = ["Open & Meteo <data>"]
        }
        ExpiresAtUtc = departure.AddHours 1.0
    }

let private descendants name (document: XDocument) =
    document.Root.Descendants(XName.Get(name, "http://www.w3.org/2000/svg")) |> Seq.toArray

[<Fact>]
let ``renderer produces escaped SVG with source metadata and plotted profile values`` () =
    let document = Meteogram.render (forecast [sample 0; sample 1; sample 2]) |> XDocument.Parse
    let serialized = document.ToString(SaveOptions.DisableFormatting)

    Assert.Equal("svg", document.Root.Name.LocalName)
    Assert.Equal("Arial, Helvetica, sans-serif", document.Root.Attribute(XName.Get("font-family")).Value)
    Assert.Contains("provider &lt;unsafe&gt;", serialized)
    Assert.Contains("Open &amp; Meteo &lt;data&gt;", serialized)
    Assert.Equal(3, descendants "circle" document |> Array.filter (fun point -> point.Attribute(XName.Get "data-series").Value = "Temperature") |> Array.length)
    Assert.Contains(descendants "circle" document, fun point ->
        point.Attribute(XName.Get "data-series").Value = "Temperature"
        && point.Attribute(XName.Get "data-value").Value = "5")

[<Fact>]
let ``renderer keeps constant ranges finite and represents missing values as gaps`` () =
    let samples = [
        { sample 0 with Surface = { (sample 0).Surface with TemperatureC = Some 5.0 } }
        { sample 1 with Surface = { (sample 1).Surface with TemperatureC = Some 5.0 } }
        { sample 2 with Surface = { (sample 2).Surface with TemperatureC = Some 5.0 } }
    ]
    let svg = Meteogram.render (forecast samples)
    let document = svg |> XDocument.Parse
    let temperaturePoints =
        descendants "circle" document
        |> Array.filter (fun point -> point.Attribute(XName.Get "data-series").Value = "Temperature")
    Assert.Equal(1, temperaturePoints |> Array.map (fun point -> point.Attribute(XName.Get "cy").Value) |> Array.distinct |> Array.length)
    Assert.DoesNotContain("NaN", svg)
    Assert.DoesNotContain("Infinity", svg)

    let gapSamples = [
        { sample 0 with Surface = { (sample 0).Surface with TemperatureC = Some 5.0 } }
        { sample 1 with Surface = { (sample 1).Surface with TemperatureC = None } }
        { sample 2 with Surface = { (sample 2).Surface with TemperatureC = Some 7.0 } }
    ]
    let gapDocument = Meteogram.render (forecast gapSamples) |> XDocument.Parse
    let temperatureSegments =
        descendants "line" gapDocument
        |> Array.filter (fun segment ->
            match segment.Attribute(XName.Get "data-series") with
            | null -> false
            | attribute -> attribute.Value = "Temperature")
    Assert.Empty temperatureSegments

[<Fact>]
let ``renderer draws zero references only when temperature and wind ranges include zero`` () =
    let crossingSamples = [
        { sample 0 with
            Surface = {
                (sample 0).Surface with
                    TemperatureC = Some -2.0
                    ApparentTemperatureC = Some -1.0
                    WindSpeed = Some 0.1<m/s>
                    WindGusts = Some 0.5<m/s>
            } }
        { sample 1 with
            Surface = {
                (sample 1).Surface with
                    TemperatureC = Some 2.0
                    ApparentTemperatureC = Some 1.0
                    WindSpeed = Some 1.0<m/s>
                    WindGusts = Some 1.5<m/s>
            } }
    ]
    let crossingDocument = Meteogram.render (forecast crossingSamples) |> XDocument.Parse
    let zeroLines document =
        descendants "line" document
        |> Array.filter (fun node ->
            node.Attribute(XName.Get "data-series")
            |> Option.ofObj
            |> Option.exists (fun attribute -> attribute.Value = "zeroReference"))
    let crossingLines = zeroLines crossingDocument
    let crossingPanels = crossingLines |> Array.map (fun node -> node.Attribute(XName.Get "data-panel").Value) |> Array.sort |> Array.toList
    Assert.Equal<string list>(["temperature"; "wind"], crossingPanels)

    let positiveSamples = [
        { sample 0 with Surface = { (sample 0).Surface with TemperatureC = Some 10.0; ApparentTemperatureC = Some 9.0; WindSpeed = Some 10.0<m/s>; WindGusts = Some 11.0<m/s> } }
        { sample 1 with Surface = { (sample 1).Surface with TemperatureC = Some 12.0; ApparentTemperatureC = Some 11.0; WindSpeed = Some 12.0<m/s>; WindGusts = Some 13.0<m/s> } }
    ]
    let positiveDocument = Meteogram.render (forecast positiveSamples) |> XDocument.Parse
    Assert.Empty(zeroLines positiveDocument)

[<Fact>]
let ``renderer draws a shared precipitation interval only once`` () =
    let document = Meteogram.render (forecast [sample 0; sample 1; sample 2]) |> XDocument.Parse
    let precipitationBars =
        descendants "rect" document
        |> Array.filter (fun bar ->
            match bar.Attribute(XName.Get "data-series") with
            | null -> false
            | attribute -> attribute.Value = "precipitation")
    Assert.Single precipitationBars |> ignore

[<Fact>]
let ``renderer distinguishes rain snow and unclassified precipitation`` () =
    let withPhase index snowfall weatherCode =
        let value = sample index
        { value with
            Surface = {
                value.Surface with
                    SnowfallWaterEquivalentMm = snowfall
                    WeatherCode = weatherCode
                    PrecipitationIntervalStartUtc = Some(departure.AddHours(float index))
                    PrecipitationIntervalEndUtc = Some(departure.AddHours(float (index + 1)))
            }
        }
    let chartSamples = [withPhase 0 None (Some 61); withPhase 1 (Some 0.5) (Some 71); withPhase 2 None None; withPhase 3 None (Some 71)]
    let document = Meteogram.render (forecast chartSamples) |> XDocument.Parse
    let bars =
        descendants "rect" document
        |> Array.filter (fun node ->
            node.Attribute(XName.Get "data-series")
            |> Option.ofObj
            |> Option.exists (fun attribute -> attribute.Value = "precipitation"))
        |> Array.map (fun node -> node.Attribute(XName.Get "data-precipitation-type").Value, node.Attribute(XName.Get "fill").Value)
        |> Set.ofArray
    Assert.Contains(("rain", "#4c8fc4"), bars)
    Assert.Contains(("snow", "#8b6cc1"), bars)
    Assert.Contains(("unclassified", "#8a8f98"), bars)

[<Fact>]
let ``endpoint charts match route wind arrow count when their series is denser`` () =
    let samples =
        [0 .. 90]
        |> List.map (fun index ->
            { sample index with
                Surface = { (sample index).Surface with WindDirectionDegrees = Some(float (index % 360)) } })
    let endpointSamples =
        [0 .. 216]
        |> List.map (fun index ->
            let value = sample 0
            { value with
                RouteSample = {
                    value.RouteSample with
                        ArrivalUtc = departure.AddHours(float index)
                        Distance = 0.0<km>
                }
            })
    let countWindArrows svg =
        let document = XDocument.Parse svg
        descendants "line" document
        |> Array.filter (fun node ->
            node.Attribute(XName.Get "data-series")
            |> Option.ofObj
            |> Option.exists (fun attribute -> attribute.Value = "windDirection"))
        |> Array.length
    let value = forecast samples
    let startPoint = { value.StartPointForecast with Samples = endpointSamples }
    let destinationPoint = { value.DestinationPointForecast with Samples = endpointSamples }

    Assert.Equal(46, countWindArrows (Meteogram.render value))
    Assert.Equal(46, countWindArrows (Meteogram.renderPoint "Start" value startPoint None))
    Assert.Equal(46, countWindArrows (Meteogram.renderPoint "Destination" value destinationPoint destinationPoint.ArrivalUtc))

[<Fact>]
let ``route wind component is positive downwind negative upwind and zero crosswind`` () =
    let windSample latitude longitude windFrom =
        let value = sample 0
        { value with
            RouteSample = {
                value.RouteSample with
                    Position = { Latitude = latitude; Longitude = longitude }
            }
            Surface = {
                value.Surface with
                    WindSpeed = Some 10.0<m/s>
                    WindDirectionDegrees = Some windFrom
            }
        }
    let componentValues windFrom =
        let document = forecast [windSample 0.0 0.0 windFrom; windSample 1.0 0.0 windFrom] |> Meteogram.render |> XDocument.Parse
        descendants "circle" document
        |> Array.filter (fun node -> node.Attribute(XName.Get "data-series").Value = "Wind along route (+tailwind / −headwind)")
        |> Array.map (fun node -> Double.Parse(node.Attribute(XName.Get "data-value").Value, Globalization.CultureInfo.InvariantCulture))
    let tailwind = componentValues 180.0
    let headwind = componentValues 0.0
    let crosswind = componentValues 90.0

    Assert.Equal(2, tailwind.Length)
    Assert.All(tailwind, fun value -> Assert.InRange(value, 9.999, 10.001))
    Assert.All(headwind, fun value -> Assert.InRange(value, -10.001, -9.999))
    Assert.All(crosswind, fun value -> Assert.InRange(value, -1e-9, 1e-9))

    let endpoint = forecast [windSample 0.0 0.0 180.0; windSample 1.0 0.0 180.0]
    let endpointChart = Meteogram.renderPoint "Start" endpoint endpoint.StartPointForecast None |> XDocument.Parse
    Assert.DoesNotContain(descendants "circle" endpointChart, fun node -> node.Attribute(XName.Get "data-series").Value = "Wind along route (+tailwind / −headwind)")

[<Fact>]
let ``renderer limits travel time and distance labels on dense routes`` () =
    let samples = [0 .. 20] |> List.map sample
    let document = Meteogram.render (forecast samples) |> XDocument.Parse
    let labels =
        descendants "text" document
        |> Array.filter (fun node ->
            match node.Attribute(XName.Get "data-axis-label") with
            | null -> false
            | attribute -> attribute.Value = "travel-time-distance")
    Assert.InRange(labels.Length, 2, 6)
    Assert.Contains(labels, fun node -> node.Value.StartsWith("0m / "))
    Assert.All(labels, fun node -> Assert.DoesNotContain("2026", node.Value))

[<Fact>]
let ``renderer labels route arrival when duration does not divide into tick steps`` () =
    let samples =
        [0 .. 2]
        |> List.map (fun index ->
            { sample index with
                RouteSample = {
                    (sample index).RouteSample with
                        Distance = float index * 5.0<km>
                        ArrivalUtc = departure.AddHours(float index * 3.5)
                } })
    let document = Meteogram.render (forecast samples) |> XDocument.Parse
    let labels =
        descendants "text" document
        |> Array.filter (fun node ->
            node.Attribute(XName.Get "data-axis-label")
            |> Option.ofObj
            |> Option.exists (fun attribute -> attribute.Value = "travel-time-distance"))

    Assert.Contains(labels, fun node -> node.Value.StartsWith("7h / 10 km"))

[<Fact>]
let ``renderer spaces travel time and distance labels on short routes`` () =
    let samples =
        [0 .. 8]
        |> List.map (fun index ->
            { sample index with
                RouteSample = {
                    (sample index).RouteSample with
                        Distance = float index * 2.0<km>
                        ArrivalUtc = departure.AddMinutes(float index * 20.0)
                } })
    let document = Meteogram.render (forecast samples) |> XDocument.Parse
    let labels =
        descendants "text" document
        |> Array.filter (fun node -> node.Attribute(XName.Get "data-axis-label") <> null)
    let bounds (label: XElement) : float * float =
        let x = Double.Parse(label.Attribute(XName.Get "x").Value, Globalization.CultureInfo.InvariantCulture)
        let width = float label.Value.Length * 6.2
        match label.Attribute(XName.Get "text-anchor").Value with
        | "start" -> x, x + width
        | "end" -> x - width, x
        | _ -> x - width / 2.0, x + width / 2.0
    let adjacentPairs = labels |> Array.pairwise
    Assert.All(adjacentPairs, fun (left, right) ->
        let _, leftEdge = bounds left
        let rightEdge, _ = bounds right
        Assert.True(rightEdge >= leftEdge + 8.0, $"Axis labels overlap: '{left.Value}' and '{right.Value}'."))

[<Fact>]
let ``renderer keeps endpoint labels and series legends separated`` () =
    let document = Meteogram.render (forecast [sample 0; sample 1; sample 2]) |> XDocument.Parse
    let axisLabels =
        descendants "text" document
        |> Array.filter (fun node ->
            match node.Attribute(XName.Get "data-axis-label") with
            | null -> false
            | attribute -> attribute.Value = "travel-time-distance")
    Assert.Equal("start", axisLabels[0].Attribute(XName.Get "text-anchor").Value)
    Assert.Equal("end", axisLabels[axisLabels.Length - 1].Attribute(XName.Get "text-anchor").Value)

    let legendY title =
        descendants "text" document
        |> Array.find (fun node -> node.Value = title)
        |> fun node -> Double.Parse(node.Attribute(XName.Get "y").Value, Globalization.CultureInfo.InvariantCulture)

    Assert.True(legendY "Apparent temperature" > legendY "Temperature")
    Assert.True(legendY "Gusts" > legendY "Wind speed")

[<Fact>]
let ``point meteograms cover nine days and mark departure and estimated arrival`` () =
    let times = [departure; departure.AddDays 4.5; departure.AddDays 9.0]
    let pointSamples =
        times
        |> List.mapi (fun index time ->
            { sample index with
                RouteSample = { (sample index).RouteSample with ArrivalUtc = time; Distance = 0.0<km> } })
    let value = forecast [sample 0; sample 1]
    let startPoint = { value.StartPointForecast with StartUtc = departure; EndUtc = departure.AddDays 9.0; Samples = pointSamples }
    let destinationPoint = { value.DestinationPointForecast with StartUtc = departure; EndUtc = departure.AddDays 9.0; Samples = pointSamples; ArrivalUtc = Some(departure.AddDays 4.5) }
    let startPoint = { startPoint with ArrivalUtc = destinationPoint.ArrivalUtc }
    let startDocument = Meteogram.renderPoint "Start" value startPoint startPoint.ArrivalUtc |> XDocument.Parse
    let destinationDocument = Meteogram.renderPoint "Destination" value destinationPoint destinationPoint.ArrivalUtc |> XDocument.Parse
    for document in [startDocument; destinationDocument] do
        let marker series =
            descendants "line" document
            |> Array.filter (fun node -> node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = series))
            |> Assert.Single
        let departureMarker = marker "route-departure"
        let arrivalMarker = marker "destination-arrival"
        Assert.Equal(departure.ToString("O"), departureMarker.Attribute(XName.Get "data-departure-utc").Value)
        Assert.Equal(departure.AddDays(4.5).ToString("O"), arrivalMarker.Attribute(XName.Get "data-arrival-utc").Value)
        Assert.Equal("142", departureMarker.Attribute(XName.Get "y1").Value)
        Assert.Equal("522", arrivalMarker.Attribute(XName.Get "y2").Value)
    Assert.Contains(descendants "text" destinationDocument, fun node -> node.Value = "Destination location · nine-day weather forecast")
    Assert.Contains(descendants "text" startDocument, fun node -> node.Value.Contains("Departure: 2026-10-20 21:00 UTC") && node.Value.Contains("Arrival: 2026-10-25 09:00 UTC"))
    for document in [startDocument; destinationDocument] do
        Assert.DoesNotContain(descendants "text" document, fun node -> node.Value = "Terrain")
        let surfaceFrames =
            descendants "rect" document
            |> Array.filter (fun node ->
                node.Attribute(XName.Get "stroke") |> Option.ofObj |> Option.exists (fun value -> value.Value = "#bbc6d4")
                && node.Attribute(XName.Get "height") |> Option.ofObj |> Option.exists (fun value -> value.Value = "112"))
        Assert.Equal(3, surfaceFrames.Length)

[<Fact>]
let ``endpoint meteograms include atmospheric plots and extend destination arrival marker`` () =
    let profile = [
        { Altitude = 500.0<m>; PressureHpa = Some 954.0; TemperatureC = Some -5.0; RelativeHumidityPercent = Some 90.0
          WindSpeed = Some 4.0<m/s>; WindDirectionDegrees = Some 180.0; CloudCoverPercent = Some 50.0 }
        { Altitude = 1000.0<m>; PressureHpa = Some 900.0; TemperatureC = Some 8.5; RelativeHumidityPercent = Some 50.0
          WindSpeed = Some 5.0<m/s>; WindDirectionDegrees = Some 190.0; CloudCoverPercent = Some 60.0 }
    ]
    let pointSamples = [
        { sample 0 with VerticalProfile = Some profile }
        { sample 1 with VerticalProfile = Some profile }
    ]
    let value = forecast [sample 0; sample 1]
    let value = { value with Metadata = { value.Metadata with VerticalProfileHeightReference = Some Vertical.heightReference } }
    let startPoint = { value.StartPointForecast with Samples = pointSamples }
    let destinationPoint = { value.DestinationPointForecast with Samples = pointSamples; ArrivalUtc = Some(departure.AddDays 4.5) }
    let startDocument = Meteogram.renderPoint "Start" value startPoint startPoint.ArrivalUtc |> XDocument.Parse
    let destinationDocument = Meteogram.renderPoint "Destination" value destinationPoint destinationPoint.ArrivalUtc |> XDocument.Parse
    for document in [startDocument; destinationDocument] do
        Assert.Contains(descendants "text" document, fun node -> node.Value = "Atmosphere")
        Assert.Contains(descendants "line" document, fun node -> node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = "temperatureContour"))
        Assert.Contains(descendants "rect" document, fun node ->
            node.Attribute(XName.Get "height") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = "448")
            && node.Attribute(XName.Get "stroke") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = "#bbc6d4"))
    let arrival =
        descendants "line" destinationDocument
        |> Array.find (fun node -> node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = "destination-arrival"))
    Assert.Equal("992", arrival.Attribute(XName.Get "y2").Value)
    Assert.DoesNotContain(descendants "text" destinationDocument, fun node -> node.Value = "Terrain")
    Assert.DoesNotContain(descendants "line" destinationDocument, fun node ->
        node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun value -> value.Value = "Terrain elevation"))

[<Fact>]
let ``point meteogram does not clamp arrivals outside its window`` () =
    let value = forecast [sample 0; sample 1]
    let startPoint = { value.DestinationPointForecast with StartUtc = departure; EndUtc = departure.AddDays 9.0 }
    for arrival in [departure.AddTicks(-1L); departure.AddDays(9.0).AddTicks(1L)] do
        let document = Meteogram.renderPoint "Destination" value startPoint (Some arrival) |> XDocument.Parse
        Assert.DoesNotContain(descendants "line" document, fun node ->
            node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = "destination-arrival"))
        Assert.Contains(descendants "text" document, fun node ->
            node.Value = "Arrival is outside this nine-day window"
            && node.Attribute(XName.Get "data-arrival-utc").Value = arrival.ToString("O"))
    let startDocument = Meteogram.renderPoint "Start" value startPoint None |> XDocument.Parse
    let labels =
        descendants "text" startDocument
        |> Array.filter (fun node -> node.Attribute(XName.Get "data-axis-label") |> Option.ofObj |> Option.exists (fun attribute -> attribute.Value = "forecast-time"))
    Assert.NotEmpty(labels)
    Assert.All(labels, fun node ->
        Assert.Contains("-", node.Value)
        Assert.DoesNotContain("km", node.Value))

[<Fact>]
let ``renderer handles a one point route without invalid coordinates`` () =
    let svg = Meteogram.render (forecast [sample 0])
    let document = XDocument.Parse svg
    Assert.Equal(1, descendants "text" document |> Array.filter (fun node -> node.Attribute(XName.Get "data-axis-label") <> null) |> Array.length)
    Assert.DoesNotContain("NaN", svg)
    Assert.DoesNotContain("Infinity", svg)

[<Fact>]
let ``renderer includes requested atmosphere panel when provider data is unavailable`` () =
    let value = forecast [sample 0; sample 1]
    let value = {
        value with
            Metadata = { value.Metadata with VerticalProfileHeightReference = Some Vertical.heightReference }
    }
    let document = Meteogram.render value |> XDocument.Parse
    Assert.Contains(descendants "text" document, fun node -> node.Value = "Atmosphere")
    Assert.Contains(descendants "text" document, fun node -> node.Value = "Atmospheric profile data unavailable")
    Assert.Contains(descendants "text" document, fun node -> node.Value.StartsWith("Atmospheric height reference:"))

[<Fact>]
let ``renderer draws humidity, temperature and height against pressure`` () =
    let profile = [
        { Altitude = 0.0<m>; PressureHpa = None; TemperatureC = None; RelativeHumidityPercent = None; WindSpeed = None
          WindDirectionDegrees = None; CloudCoverPercent = None }
        { Altitude = 500.0<m>; PressureHpa = Some 954.0; TemperatureC = Some 8.5; RelativeHumidityPercent = Some 90.0; WindSpeed = Some 4.0<m/s>
          WindDirectionDegrees = Some 180.0; CloudCoverPercent = Some 50.0 }
        { Altitude = 750.0<m>; PressureHpa = Some 925.0; TemperatureC = Some 4.0; RelativeHumidityPercent = Some 75.0; WindSpeed = None
          WindDirectionDegrees = None; CloudCoverPercent = None }
        { Altitude = 875.0<m>; PressureHpa = Some 912.0; TemperatureC = Some 1.0; RelativeHumidityPercent = Some 50.0; WindSpeed = None
          WindDirectionDegrees = None; CloudCoverPercent = None }
        { Altitude = 1000.0<m>; PressureHpa = Some 900.0; TemperatureC = Some -5.0; RelativeHumidityPercent = Some 10.0; WindSpeed = None
          WindDirectionDegrees = None; CloudCoverPercent = None }
        { Altitude = 1125.0<m>; PressureHpa = Some 887.0; TemperatureC = Some -10.0; RelativeHumidityPercent = Some 100.0; WindSpeed = None
          WindDirectionDegrees = None; CloudCoverPercent = None }
    ]
    let svg = Meteogram.render (forecast [
        { sample 0 with VerticalProfile = Some profile }
        { sample 1 with VerticalProfile = Some profile }
    ])
    let document = XDocument.Parse svg
    Assert.Contains(descendants "line" document, fun node -> node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun value -> value.Value = "humidityContour"))
    let humidityContours =
        descendants "line" document
        |> Array.filter (fun node ->
            match node.Attribute(XName.Get "data-series") with
            | null -> false
            | attribute -> attribute.Value = "humidityContour")
        |> Array.map (fun node -> node.Attribute(XName.Get "data-value").Value, node.Attribute(XName.Get "stroke").Value)
        |> Map.ofArray
    Assert.Equal("#D1D5DB", humidityContours["20"])
    Assert.Equal("#D1D5DB", humidityContours["40"])
    Assert.Equal("#D1D5DB", humidityContours["60"])
    Assert.Equal("#D1D5DB", humidityContours["80"])
    let humidityCells =
        descendants "rect" document
        |> Array.filter (fun node ->
            node.Attribute(XName.Get "data-series")
            |> Option.ofObj
            |> Option.exists (fun value -> value.Value = "verticalHumidity"))
    Assert.Contains(humidityCells, fun node -> node.Attribute(XName.Get "data-humidity-percent").Value = "90" && node.Attribute(XName.Get "fill").Value = "#B2B2B2")
    Assert.Contains(humidityCells, fun node -> node.Attribute(XName.Get "data-humidity-percent").Value = "100" && node.Attribute(XName.Get "fill").Value = "#808080")
    Assert.Contains(humidityCells, fun node -> node.Attribute(XName.Get "data-humidity-percent").Value = "75" && node.Attribute(XName.Get "fill").Value = "#FFFFFF")
    Assert.Contains(humidityCells, fun node -> node.Attribute(XName.Get "data-humidity-percent").Value = "50" && node.Attribute(XName.Get "fill").Value <> "#FFFFFF")
    Assert.Contains(humidityCells, fun node -> node.Attribute(XName.Get "data-humidity-percent").Value = "10" && node.Attribute(XName.Get "fill").Value = "#22ACE9")
    let humidityGradient =
        descendants "linearGradient" document
        |> Array.find (fun node -> node.Attribute(XName.Get "id").Value = "humidity-gradient")
    Assert.Contains(humidityGradient.Elements(XName.Get("stop", "http://www.w3.org/2000/svg")), fun stop ->
        stop.Attribute(XName.Get "offset").Value = "75%"
        && stop.Attribute(XName.Get "stop-color").Value = "#FFFFFF")
    Assert.Contains(humidityGradient.Elements(XName.Get("stop", "http://www.w3.org/2000/svg")), fun stop ->
        stop.Attribute(XName.Get "offset").Value = "100%"
        && stop.Attribute(XName.Get "stop-color").Value = "#808080")
    Assert.Contains(descendants "rect" document, fun node -> node.Attribute(XName.Get "data-legend") |> Option.ofObj |> Option.exists (fun value -> value.Value = "humidity"))
    Assert.Contains(descendants "line" document, fun node -> node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun value -> value.Value = "temperatureContour"))
    let temperatureLabels =
        descendants "text" document
        |> Array.filter (fun node ->
            node.Attribute(XName.Get "data-series")
            |> Option.ofObj
            |> Option.exists (fun value -> value.Value = "temperatureContourLabel"))
    Assert.NotEmpty temperatureLabels
    Assert.All(temperatureLabels, fun node -> Assert.EndsWith("°C", node.Value))
    Assert.Contains(temperatureLabels, fun node -> node.Value = "0°C")
    Assert.Contains(descendants "line" document, fun node -> node.Attribute(XName.Get "data-series") |> Option.ofObj |> Option.exists (fun value -> value.Value = "heightContour"))
    Assert.Contains(descendants "polygon" document, fun node -> node.Attribute(XName.Get "data-series").Value = "terrainMask")
    Assert.Contains(descendants "text" document, fun node -> node.Value = "Pressure (hPa)")
    Assert.Contains(descendants "text" document, fun node -> node.Value = "Atmosphere")
    let atmosphericPlot =
        descendants "rect" document
        |> Array.find (fun node ->
            node.Attribute(XName.Get "stroke") |> Option.ofObj |> Option.exists (fun value -> value.Value = "#bbc6d4")
            && node.Attribute(XName.Get "fill") |> Option.ofObj |> Option.exists (fun value -> value.Value = "#ffffff")
            && node.Attribute(XName.Get "height").Value = "448")
    Assert.Equal("448", atmosphericPlot.Attribute(XName.Get "height").Value)
    let nearSurfaceHumidity =
        humidityCells
        |> Array.find (fun node -> node.Attribute(XName.Get "data-pressure-hpa").Value = "954")
    let pressurePlotBottom =
        Double.Parse(atmosphericPlot.Attribute(XName.Get "y").Value, Globalization.CultureInfo.InvariantCulture)
        + Double.Parse(atmosphericPlot.Attribute(XName.Get "height").Value, Globalization.CultureInfo.InvariantCulture)
    let humidityCellBottom =
        Double.Parse(nearSurfaceHumidity.Attribute(XName.Get "y").Value, Globalization.CultureInfo.InvariantCulture)
        + Double.Parse(nearSurfaceHumidity.Attribute(XName.Get "height").Value, Globalization.CultureInfo.InvariantCulture)
    Assert.Equal(pressurePlotBottom, humidityCellBottom, 2)
    let tickY pressure =
        descendants "text" document
        |> Array.find (fun node ->
            node.Attribute(XName.Get "data-pressure-tick")
            |> Option.ofObj
            |> Option.exists (fun value -> value.Value = pressure))
        |> fun node -> Double.Parse(node.Attribute(XName.Get "y").Value, Globalization.CultureInfo.InvariantCulture)
    Assert.True(tickY "1000" > tickY "300", "Pressure must decrease as the vertical position rises.")
    Assert.Equal(tickY "1000" - tickY "850", tickY "850" - tickY "700", 6)

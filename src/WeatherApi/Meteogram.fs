namespace WeatherApi

open System
open System.Globalization
open System.Xml.Linq
open Domain

module Meteogram =
    let private svgNamespace = XNamespace.Get "http://www.w3.org/2000/svg"
    let private plotLeft = 120.0
    let private plotRight = 1060.0
    let private plotWidth = plotRight - plotLeft
    let private panelHeight = 112.0
    let private panelGap = 22.0
    let private panelTop = 142.0
    let private verticalPanelHeight = panelHeight * 4.0

    let private attribute (name: string) (value: string) = XAttribute(XName.Get name, value)
    let private element name attributes children =
        let content =
            Array.append
                (attributes |> List.map box |> List.toArray)
                (children |> List.toArray)
        XElement(svgNamespace + name, content)
    let private text (value: string) = box (XText value)
    let private formatted (value: float) = value.ToString("0.##", CultureInfo.InvariantCulture)
    let private precise (value: float) = value.ToString("R", CultureInfo.InvariantCulture)
    let private attr (name: string) (value: string) = attribute name value

    let private line x1 y1 x2 y2 color width extra =
        element "line"
            ([ attr "x1" (formatted x1); attr "y1" (formatted y1)
               attr "x2" (formatted x2); attr "y2" (formatted y2)
               attr "stroke" color; attr "stroke-width" (formatted width) ] @ extra) []

    let private label x y value color size extra =
        element "text"
            ([ attr "x" (formatted x); attr "y" (formatted y)
               attr "fill" color; attr "font-size" (formatted size) ] @ extra)
            [ text value ]

    let private panelY index = panelTop + float index * (panelHeight + panelGap)

    let private niceStep rawStep =
        if rawStep <= 0.0 then 1.0
        else
            let magnitude = 10.0 ** floor (log10 rawStep)
            let normalized = rawStep / magnitude
            let rounded =
                if normalized <= 1.0 then 1.0
                elif normalized <= 2.0 then 2.0
                elif normalized <= 5.0 then 5.0
                else 10.0
            rounded * magnitude

    let private numericRange values =
        match values with
        | [] -> 0.0, 1.0
        | _ ->
            let low = List.min values
            let high = List.max values
            let range = if high > low then high - low else max 1.0 (abs high * 0.24)
            let padding = if high > low then range * 0.12 else range / 2.0
            let step = niceStep ((range + 2.0 * padding) / 2.0)
            floor ((low - padding) / step) * step,
            ceil ((high + padding) / step) * step

    let private xPosition (samples: ForecastSample array) index =
        let duration = samples |> Array.tryLast |> Option.map (fun sample -> sample.RouteSample.ArrivalUtc - samples[0].RouteSample.ArrivalUtc) |> Option.defaultValue TimeSpan.Zero
        let ratio =
            if duration.TotalSeconds > 0.0 then
                (samples[index].RouteSample.ArrivalUtc - samples[0].RouteSample.ArrivalUtc).TotalSeconds / duration.TotalSeconds
            elif samples.Length = 1 then 0.5
            else float index / float (samples.Length - 1)
        plotLeft + max 0.0 (min 1.0 ratio) * plotWidth

    type private HorizontalAxis =
        | RouteTravelTime
        | ForecastDate

    type private AxisTick = {
        X: float
        Label: string
    }

    let private axisLabelKind = function
        | RouteTravelTime -> "travel-time-distance"
        | ForecastDate -> "forecast-time"

    let private niceTimeStep seconds =
        [ 300.0; 600.0; 900.0; 1800.0; 3600.0; 7200.0; 10800.0; 14400.0; 21600.0
          28800.0; 43200.0; 86400.0; 172800.0; 259200.0; 432000.0; 604800.0; 1209600.0; 2592000.0 ]
        |> List.tryFind (fun step -> step >= seconds)
        |> Option.defaultValue 2592000.0

    let private xPositionAtTime (samples: ForecastSample array) (time: DateTimeOffset) =
        let startTime = samples[0].RouteSample.ArrivalUtc
        let endTime = samples[samples.Length - 1].RouteSample.ArrivalUtc
        let duration = (endTime - startTime).TotalSeconds
        let ratio =
            if duration > 0.0 then (time - startTime).TotalSeconds / duration
            else 0.5
        plotLeft + max 0.0 (min 1.0 ratio) * plotWidth

    let private labelDays (duration: TimeSpan) =
        let days = int duration.TotalDays
        if duration.Hours = 0 then $"{days}d" else $"{days}d {duration.Hours}h"

    let private labelHours (duration: TimeSpan) =
        let hours = int duration.TotalHours
        if duration.Minutes = 0 then $"{hours}h" else $"{hours}h {duration.Minutes}m"

    let private labelMinutes (duration: TimeSpan) =
        let minutes = int duration.TotalMinutes
        if duration.Seconds = 0 then $"{minutes}m" else $"{minutes}m {duration.Seconds}s"

    let private elapsedLabel (duration: TimeSpan) =
        if duration <= TimeSpan.Zero then "0m"
        elif duration.TotalDays >= 1.0 then labelDays duration
        elif duration.TotalHours >= 1.0 then labelHours duration
        elif duration.TotalMinutes >= 1.0 then labelMinutes duration
        else $"{int duration.TotalSeconds}s"

    let private axisTicks (samples: ForecastSample array) axis =
        if samples.Length = 0 then []
        else
            let startTime = samples[0].RouteSample.ArrivalUtc
            let endTime = samples[samples.Length - 1].RouteSample.ArrivalUtc
            let durationSeconds = max 0.0 (endTime - startTime).TotalSeconds
            match axis with
            | RouteTravelTime when durationSeconds > 0.0 ->
                let step = niceTimeStep (durationSeconds / 5.0)
                let tickCount = int (durationSeconds / step)
                let regularTicks = [ 0 .. tickCount ] |> List.map (fun index -> float index * step)
                let elapsedTicks =
                    if float tickCount * step < durationSeconds then regularTicks @ [durationSeconds]
                    else regularTicks
                elapsedTicks
                |> List.map (fun elapsedSeconds ->
                    let time = startTime.AddSeconds elapsedSeconds
                    let routeRatio = elapsedSeconds / durationSeconds
                    let distance =
                        let first = float samples[0].RouteSample.Distance
                        let last = float samples[samples.Length - 1].RouteSample.Distance
                        first + (last - first) * routeRatio
                    { X = xPositionAtTime samples time
                      Label = $"{elapsedLabel (TimeSpan.FromSeconds elapsedSeconds)} / {formatted distance} km" })
            | RouteTravelTime ->
                [ { X = xPosition samples 0
                    Label = $"{elapsedLabel TimeSpan.Zero} / {formatted (float samples[0].RouteSample.Distance)} km" } ]
            | ForecastDate when durationSeconds > 0.0 ->
                let step = niceTimeStep (durationSeconds / 5.0)
                let stepTicks = int64 (step * float TimeSpan.TicksPerSecond)
                let startTicks = startTime.UtcDateTime.Ticks
                let firstAlignedTicks = ((startTicks + stepTicks - 1L) / stepTicks) * stepTicks
                let alignedTimes =
                    Seq.unfold (fun ticks ->
                        if ticks <= endTime.UtcDateTime.Ticks then Some(DateTimeOffset(ticks, TimeSpan.Zero), ticks + stepTicks)
                        else None) firstAlignedTicks
                alignedTimes
                |> Seq.map (fun time ->
                    let label =
                        if step >= 86400.0 then time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        else time.ToString("MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
                    { X = xPositionAtTime samples time; Label = label })
                |> Seq.toList
            | ForecastDate ->
                [ { X = xPosition samples 0
                    Label = startTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) } ]

    let private addPanelFrame index title units low high =
        let top = panelY index
        let bottom = top + panelHeight
        let values = [ high; (low + high) / 2.0; low ]
        let grid =
            values
            |> List.mapi (fun tickIndex value ->
                let y = top + float tickIndex * panelHeight / 2.0
                [ line plotLeft y plotRight y "#d7dee8" 1.0 []
                  label (plotLeft - 10.0) (y + 4.0) (formatted value) "#526174" 12.0 [attr "text-anchor" "end"] ])
            |> List.concat
        [ element "rect" [attr "x" (formatted plotLeft); attr "y" (formatted top);
                           attr "width" (formatted plotWidth); attr "height" (formatted panelHeight);
                           attr "fill" "#ffffff"; attr "stroke" "#bbc6d4"] []
          yield! grid
          label 18.0 (top + 20.0) title "#19283b" 14.0 [attr "font-weight" "bold"]
          label 18.0 (top + 39.0) units "#526174" 12.0 [] ]

    let private seriesValues getter (samples: ForecastSample array) =
        samples |> Array.map (fun sample -> getter sample)

    let private lineSeriesFromValues (samples: ForecastSample array) index title color legendRow (low, high) (values: float option array) =
        let top = panelY index
        let yPosition value = top + (high - value) / (high - low) * panelHeight
        let segments =
            values
            |> Array.pairwise
            |> Array.mapi (fun segmentIndex (startValue, endValue) ->
                match startValue, endValue with
                | Some startValue, Some endValue ->
                    [ line (xPosition samples segmentIndex) (yPosition startValue)
                        (xPosition samples (segmentIndex + 1)) (yPosition endValue) color 2.5
                        [attr "data-series" title; attr "data-value-start" (precise startValue); attr "data-value-end" (precise endValue)] ]
                | _ -> [])
            |> Array.toList
            |> List.concat
        let points =
            values
            |> Array.mapi (fun sampleIndex value ->
                value
                |> Option.map (fun measurement ->
                    element "circle"
                        [attr "cx" (formatted (xPosition samples sampleIndex)); attr "cy" (formatted (yPosition measurement))
                         attr "r" "3.5"; attr "fill" color; attr "data-series" title
                         attr "data-value" (precise measurement)]
                        [element "title" [] [text $"{title}: {formatted measurement}"]]))
            |> Array.choose id
            |> Array.toList
        let legend = label (plotRight - 5.0) (top + 18.0 + float legendRow * 16.0) title color 12.0 [attr "text-anchor" "end"]
        [yield! segments; yield! points; legend]

    let private lineSeries samples index title color legendRow range getter =
        lineSeriesFromValues samples index title color legendRow range (seriesValues getter samples)

    let private zeroLine index panelName (low, high) =
        if low <= 0.0 && high >= 0.0 then
            let y = panelY index + high / (high - low) * panelHeight
            [line plotLeft y plotRight y "#65758b" 1.4
                [attr "stroke-dasharray" "4 3"; attr "data-series" "zeroReference"
                 attr "data-panel" panelName; attr "data-value" "0"]]
        else []

    let private panel index title units values hasData overlay =
        let low, high = numericRange values
        let frame = addPanelFrame index title units low high
        let noData =
            if not hasData then
                [ label ((plotLeft + plotRight) / 2.0) (panelY index + panelHeight / 2.0)
                    "No data available" "#718096" 14.0 [attr "text-anchor" "middle"] ]
            else []
        [yield! frame; yield! overlay low high; yield! noData]

    let private temperaturePanel samples =
        let temperatureValues = seriesValues (fun sample -> sample.Surface.TemperatureC) samples |> Array.choose id |> Array.toList
        let apparentValues = seriesValues (fun sample -> sample.Surface.ApparentTemperatureC) samples |> Array.choose id |> Array.toList
        let range = numericRange (temperatureValues @ apparentValues)
        let temperatureNodes = lineSeries samples 0 "Temperature" "#c24132" 0 range (fun sample -> sample.Surface.TemperatureC)
        let apparentNodes = lineSeries samples 0 "Apparent temperature" "#d08b25" 1 range (fun sample -> sample.Surface.ApparentTemperatureC)
        panel 0 "Temperature" "°C" (temperatureValues @ apparentValues)
            (not (List.isEmpty temperatureValues && List.isEmpty apparentValues))
            (fun _ _ -> zeroLine 0 "temperature" range @ temperatureNodes @ apparentNodes)

    type private PrecipitationPhase = Rain | Snow | Unclassified

    type private PrecipitationBar = {
        Index: int
        AmountMm: float
        IntervalUtc: (DateTimeOffset * DateTimeOffset) option
        Phase: PrecipitationPhase
    }

    let private isSnowCode = function
        | Some (71 | 73 | 75 | 77 | 85 | 86) -> true
        | _ -> false

    let private precipitationPhase (sample: ForecastSample) =
        match sample.Surface.SnowfallWaterEquivalentMm, sample.Surface.WeatherCode with
        | Some snowfall, _ when snowfall > 0.0 -> Snow
        | Some _, _ -> Rain
        | None, Some code when isSnowCode (Some code) -> Snow
        | None, Some _ -> Rain
        | None, None -> Unclassified

    let private precipitationSamples samples =
        let _, selected =
            samples
            |> Array.mapi (fun index sample -> index, sample)
            |> Array.fold (fun (seen, accumulated) (index, sample) ->
                match sample.Surface.PrecipitationMm with
                | None -> seen, accumulated
                | Some amount ->
                    match sample.Surface.PrecipitationIntervalStartUtc, sample.Surface.PrecipitationIntervalEndUtc with
                    | Some startUtc, Some endUtc ->
                        let key = startUtc, endUtc
                        if Set.contains key seen then seen, accumulated
                        else
                            Set.add key seen,
                            { Index = index
                              AmountMm = amount
                              IntervalUtc = Some key
                              Phase = precipitationPhase sample } :: accumulated
                    | _ -> seen, { Index = index; AmountMm = amount; IntervalUtc = None; Phase = precipitationPhase sample } :: accumulated) (Set.empty, [])
        selected |> List.rev

    let private precipitationPanel samples =
        let precipitation = precipitationSamples samples
        let amounts = precipitation |> List.map _.AmountMm
        let probabilities = samples |> Array.choose (fun sample -> sample.Surface.PrecipitationProbabilityPercent) |> Array.toList
        let low = 0.0
        let highestAmount = amounts |> List.fold max 0.0
        let high = max 1.0 (highestAmount * 1.12)
        let top = panelY 1
        let bottom = top + panelHeight
        let slotWidth = plotWidth / float (max 2 samples.Length)
        let zeroY = bottom
        let bars =
            precipitation
            |> List.map (fun bar ->
                let x = xPosition samples bar.Index - slotWidth * 0.28
                let valueY = top + (high - bar.AmountMm) / (high - low) * panelHeight
                let precipitationType, color =
                    match bar.Phase with
                    | Rain -> "rain", "#4c8fc4"
                    | Snow -> "snow", "#8b6cc1"
                    | Unclassified -> "unclassified", "#8a8f98"
                let title =
                    match bar.IntervalUtc with
                    | Some(startUtc, endUtc) -> $"{precipitationType} precipitation {formatted bar.AmountMm} mm, {startUtc:O} to {endUtc:O}"
                    | None -> $"{precipitationType} precipitation {formatted bar.AmountMm} mm"
                element "rect"
                    [attr "x" (formatted x); attr "y" (formatted (min valueY zeroY)); attr "width" (formatted (slotWidth * 0.56))
                     attr "height" (formatted (max 1.0 (abs (zeroY - valueY)))); attr "fill" color
                     attr "data-series" "precipitation"; attr "data-precipitation-type" precipitationType
                     attr "data-value" (precise bar.AmountMm)]
                    [element "title" [] [text title]])
        let probabilityNodes =
            let points = samples |> Array.map (fun sample -> sample.Surface.PrecipitationProbabilityPercent)
            let segments =
                points |> Array.pairwise |> Array.mapi (fun index (left, right) ->
                    match left, right with
                    | Some a, Some b ->
                        let y a = top + (100.0 - a) / 100.0 * panelHeight
                        [line (xPosition samples index) (y a) (xPosition samples (index + 1)) (y b) "#345f9b" 2.0
                            [attr "data-series" "precipitationProbability"; attr "data-value-start" (precise a); attr "data-value-end" (precise b)]]
                    | _ -> []) |> Array.toList |> List.concat
            let marks =
                points
                |> Array.mapi (fun index value ->
                    value |> Option.map (fun number ->
                        let y = top + (100.0 - number) / 100.0 * panelHeight
                        element "circle"
                            [attr "cx" (formatted (xPosition samples index)); attr "cy" (formatted y); attr "r" "3"
                             attr "fill" "#345f9b"; attr "data-series" "precipitationProbability"; attr "data-value" (precise number)] []))
                |> Array.choose id
                |> Array.toList
            let ticks =
                [100.0; 50.0; 0.0]
                |> List.mapi (fun index value ->
                    let y = top + float index * panelHeight / 2.0
                    label (plotRight + 10.0) (y + 4.0) (formatted value) "#345f9b" 11.0 [attr "text-anchor" "start"])
            segments @ marks @ ticks @ [label (plotRight - 5.0) (top + 18.0) "Probability (%)" "#345f9b" 12.0 [attr "text-anchor" "end"]]
        let frame = addPanelFrame 1 "Precipitation" "mm / %" low high
        let precipitationLegend =
            [ element "rect" [attr "x" "210"; attr "y" (formatted (top + 8.0)); attr "width" "10"; attr "height" "10"; attr "fill" "#4c8fc4"; attr "data-legend" "rain"] []
              label 225.0 (top + 17.0) "Rain" "#39495c" 10.0 []
              element "rect" [attr "x" "270"; attr "y" (formatted (top + 8.0)); attr "width" "10"; attr "height" "10"; attr "fill" "#8b6cc1"; attr "data-legend" "snow"] []
              label 285.0 (top + 17.0) "Snow" "#39495c" 10.0 []
              element "rect" [attr "x" "330"; attr "y" (formatted (top + 8.0)); attr "width" "10"; attr "height" "10"; attr "fill" "#8a8f98"; attr "data-legend" "unclassified"] []
              label 345.0 (top + 17.0) "Unknown" "#39495c" 10.0 [] ]
        let noData =
            if List.isEmpty amounts && List.isEmpty probabilities then
                [label ((plotLeft + plotRight) / 2.0) (top + panelHeight / 2.0) "No data available" "#718096" 14.0 [attr "text-anchor" "middle"]]
            else []
        [yield! frame; yield! precipitationLegend; yield! bars; yield! probabilityNodes; yield! noData]

    let private routeBearingDegrees (fromPosition: Position) (toPosition: Position) =
        let radians degrees = degrees * Math.PI / 180.0
        let latitude1 = radians fromPosition.Latitude
        let latitude2 = radians toPosition.Latitude
        let longitudeDifference =
            ((toPosition.Longitude - fromPosition.Longitude + 540.0) % 360.0 - 180.0)
            |> radians
        let eastward = sin longitudeDifference * cos latitude2
        let northward =
            cos latitude1 * sin latitude2
            - sin latitude1 * cos latitude2 * cos longitudeDifference
        if abs eastward + abs northward < 1e-12 then None
        else
            let degrees = atan2 eastward northward * 180.0 / Math.PI
            Some((degrees + 360.0) % 360.0)

    let private windAlongRouteComponents (samples: ForecastSample array) =
        let segmentBearings =
            samples
            |> Array.pairwise
            |> Array.map (fun (startSample, endSample) ->
                routeBearingDegrees startSample.RouteSample.Position endSample.RouteSample.Position)
        samples
        |> Array.mapi (fun sampleIndex sample ->
            let bearing =
                segmentBearings
                |> Array.tryItem sampleIndex
                |> Option.flatten
                |> Option.orElseWith (fun () -> segmentBearings |> Array.tryItem (sampleIndex - 1) |> Option.flatten)
            match bearing, sample.Surface.WindSpeed, sample.Surface.WindDirectionDegrees with
            | Some travelBearing, Some speed, Some windFrom ->
                let difference = (windFrom - travelBearing) * Math.PI / 180.0
                Some(-float speed * cos difference)
            | _ -> None)

    let private windPanel (requestedArrowCount: int option) (includeRouteComponent: bool) samples =
        let speedValues = seriesValues (fun sample -> sample.Surface.WindSpeed |> Option.map float) samples |> Array.choose id |> Array.toList
        let gustValues = seriesValues (fun sample -> sample.Surface.WindGusts |> Option.map float) samples |> Array.choose id |> Array.toList
        let routeComponents = if includeRouteComponent then Some(windAlongRouteComponents samples) else None
        let componentValues = routeComponents |> Option.map (Array.choose id >> Array.toList) |> Option.defaultValue []
        let range = numericRange (speedValues @ gustValues @ componentValues)
        let speedNodes = lineSeries samples 2 "Wind speed" "#297452" 0 range (fun sample -> sample.Surface.WindSpeed |> Option.map float)
        let gustNodes = lineSeries samples 2 "Gusts" "#7455a1" 1 range (fun sample -> sample.Surface.WindGusts |> Option.map float)
        let componentNodes =
            routeComponents
            |> Option.map (lineSeriesFromValues samples 2 "Wind along route (+tailwind / −headwind)" "#c24132" 2 range)
            |> Option.defaultValue []
        let top = panelY 2
        let bottom = top + panelHeight
        let directionSamples =
            samples
            |> Array.mapi (fun index sample -> index, sample.Surface.WindDirectionDegrees)
            |> Array.choose (fun (index, direction) ->
                direction |> Option.map (fun degrees -> index, degrees))
        let arrowCount =
            requestedArrowCount
            |> Option.map (min directionSamples.Length)
            |> Option.defaultValue ((directionSamples.Length + 1) / 2)
        let selectedDirectionIndices =
            if arrowCount = directionSamples.Length then
                [0 .. arrowCount - 1] |> Set.ofList
            elif arrowCount = 1 then
                Set.singleton ((directionSamples.Length - 1) / 2)
            else
                [0 .. arrowCount - 1]
                |> List.map (fun index ->
                    int (Math.Round(float index * float (directionSamples.Length - 1) / float (arrowCount - 1))))
                |> Set.ofList
        let directions =
            directionSamples
            |> Array.indexed
            |> Array.choose (fun (directionIndex, (index, degrees)) ->
                if not (Set.contains directionIndex selectedDirectionIndices) then None
                else
                    let x = xPosition samples index
                    let y = bottom - 18.0
                    let rotation = (degrees + 180.0) % 360.0
                    Some(element "line"
                        [attr "x1" (formatted x); attr "y1" (formatted (y + 6.0)); attr "x2" (formatted x); attr "y2" (formatted (y - 6.0))
                         attr "stroke" "#19283b"; attr "stroke-width" "1.8"; attr "marker-end" "url(#wind-arrow)"
                         attr "transform" $"rotate({formatted rotation} {formatted x} {formatted y})"
                         attr "data-series" "windDirection"; attr "data-value" (precise degrees)]
                        [element "title" [] [text $"Wind direction from {formatted degrees} degrees"]]))
            |> Array.toList
        let values = speedValues @ gustValues @ componentValues
        let hasDirection = samples |> Array.exists (fun sample -> sample.Surface.WindDirectionDegrees.IsSome)
        panel 2 "Wind" "m/s" values (not (List.isEmpty values) || hasDirection)
            (fun _ _ -> zeroLine 2 "wind" range @ speedNodes @ gustNodes @ componentNodes @ directions)

    let private elevationPanel samples =
        let values = seriesValues (fun sample -> sample.RouteSample.TerrainElevation |> Option.map float) samples |> Array.choose id |> Array.toList
        let nodes = lineSeries samples 3 "Terrain elevation" "#855b38" 0 (numericRange values) (fun sample -> sample.RouteSample.TerrainElevation |> Option.map float)
        panel 3 "Terrain" "m" values (not (List.isEmpty values)) (fun _ _ -> nodes)

    let private temperatureColor value =
        let amount = max 0.0 (min 1.0 ((value + 40.0) / 80.0))
        let interpolate start finish = int (float start + (float (finish - start) * amount))
        let red = interpolate 33 178
        let green = interpolate 102 24
        let blue = interpolate 172 43
        $"#{red:X2}{green:X2}{blue:X2}"

    let private humidityColor value =
        let amount = max 0.0 (min 1.0 (value / 100.0))
        let interpolate low middle high =
            if amount <= 0.75 then
                let segment = amount / 0.75
                int (float low + (float (middle - low) * segment))
            else
                let segment = (amount - 0.75) / 0.25
                int (float middle + (float (high - middle) * segment))
        let red = interpolate 0 255 128
        let green = interpolate 160 255 128
        let blue = interpolate 230 255 128
        $"#{red:X2}{green:X2}{blue:X2}"

    let private minimumPressure = 250.0
    let private maximumPressure = 1000.0

    let private pressurePosition top pressure =
        let bounded = max minimumPressure (min maximumPressure pressure)
        top + (bounded - minimumPressure) / (maximumPressure - minimumPressure) * verticalPanelHeight

    let private pressureLines top =
        [1000.0; 850.0; 700.0; 500.0; 300.0]
        |> List.collect (fun pressure ->
            let y = pressurePosition top pressure
            [ line plotLeft y plotRight y "#d7dee8" 1.0 []
              label (plotLeft - 10.0) (y + 4.0) (formatted pressure) "#526174" 11.0
                [attr "text-anchor" "end"; attr "data-pressure-tick" (formatted pressure)] ])

    let private pressureAtAltitude target sample =
        let levels = sample.VerticalProfile |> Option.defaultValue []
        let pairs =
            levels
            |> List.choose (fun level -> level.PressureHpa |> Option.map (fun pressure -> float level.Altitude, pressure))
            |> List.pairwise
        let interpolate (lowHeight, lowPressure) (highHeight, highPressure) =
            let fraction = (target - lowHeight) / (highHeight - lowHeight)
            exp (log lowPressure + (log highPressure - log lowPressure) * fraction)
        pairs
        |> List.tryPick (fun ((lowHeight, lowPressure), (highHeight, highPressure)) ->
            if lowHeight <= target && target <= highHeight then Some(interpolate (lowHeight, lowPressure) (highHeight, highPressure))
            else None)

    let private pressureCrossing target select levels =
        levels
        |> List.pairwise
        |> List.tryPick (fun (lower, upper) ->
            match select lower, select upper, lower.PressureHpa, upper.PressureHpa with
            | Some low, Some high, Some lowPressure, Some highPressure
                when (low <= target && target <= high) || (high <= target && target <= low) ->
                if high = low then Some lowPressure
                else
                    let fraction = (target - low) / (high - low)
                    Some(exp (log lowPressure + (log highPressure - log lowPressure) * fraction))
            | _ -> None)

    let private contourLines samples top seriesName select targets colorFor width dash labelSuffix =
        let extraAttributes target =
            [attr "data-series" seriesName; attr "data-value" (formatted target)]
            @ (if String.IsNullOrEmpty dash then [] else [attr "stroke-dasharray" dash])
        targets
        |> List.collect (fun target ->
            let points =
                samples
                |> Array.mapi (fun sampleIndex sample ->
                    sample.VerticalProfile
                    |> Option.defaultValue []
                    |> pressureCrossing target select
                    |> Option.map (fun pressure -> xPosition samples sampleIndex, pressure))
            let segments =
                points
                |> Array.pairwise
                |> Array.choose (fun (left, right) ->
                    match left, right with
                    | Some(x1, p1), Some(x2, p2) ->
                        Some(line x1 (pressurePosition top p1) x2 (pressurePosition top p2) (colorFor target) width (extraAttributes target))
                    | _ -> None)
            let labelNode =
                labelSuffix
                |> Option.bind (fun suffix ->
                    points
                    |> Array.tryItem (points.Length / 2)
                    |> Option.flatten
                    |> Option.orElseWith (fun () -> points |> Array.tryPick id)
                    |> Option.map (fun (x, pressure) ->
                        label (x + 4.0) (pressurePosition top pressure - 4.0) ($"{formatted target}{suffix}") "#263548" 10.0
                            [attr "data-series" (seriesName + "Label"); attr "data-value" (formatted target)
                             attr "paint-order" "stroke"; attr "stroke" "#ffffff"; attr "stroke-width" "3"]))
            Array.append segments (labelNode |> Option.toArray)
            |> Array.toList)

    let private humidityCells samples top bottom =
        samples
        |> Array.mapi (fun sampleIndex sample ->
            let center = xPosition samples sampleIndex
            let left =
                if sampleIndex = 0 then plotLeft
                else (xPosition samples (sampleIndex - 1) + center) / 2.0
            let right =
                if sampleIndex = samples.Length - 1 then plotRight
                else (center + xPosition samples (sampleIndex + 1)) / 2.0
            let levels = sample.VerticalProfile |> Option.defaultValue [] |> List.toArray
            levels
            |> Array.mapi (fun levelIndex level ->
                match level.PressureHpa, level.RelativeHumidityPercent with
                | Some pressure, Some humidity ->
                    let previousBoundary =
                        levels
                        |> Array.take levelIndex
                        |> Array.choose _.PressureHpa
                        |> Array.tryLast
                        |> Option.map (fun previous -> (previous + pressure) / 2.0)
                        |> Option.defaultValue maximumPressure
                    let nextBoundary =
                        levels
                        |> Array.skip (levelIndex + 1)
                        |> Array.choose _.PressureHpa
                        |> Array.tryHead
                        |> Option.map (fun next -> (pressure + next) / 2.0)
                        |> Option.defaultValue minimumPressure
                    let firstBoundary = pressurePosition top previousBoundary
                    let secondBoundary = pressurePosition top nextBoundary
                    let y = max top (min firstBoundary secondBoundary)
                    let cellBottom = min bottom (max firstBoundary secondBoundary)
                    if cellBottom <= y then None
                    else
                        Some(
                            element "rect"
                                [attr "x" (formatted left); attr "y" (formatted y)
                                 attr "width" (formatted (right - left)); attr "height" (formatted (cellBottom - y))
                                 attr "fill" (humidityColor humidity); attr "fill-opacity" "0.82"
                                 attr "data-series" "verticalHumidity"
                                 attr "data-pressure-hpa" (formatted pressure)
                                 attr "data-humidity-percent" (formatted humidity)]
                                [element "title" [] [text $"Relative humidity: {formatted humidity} percent at {formatted pressure} hPa"]])
                | _ -> None)
            |> Array.choose id
            |> Array.toList)
        |> Array.toList
        |> List.concat

    let private heightContours samples top =
        [1000.0; 2000.0; 3000.0; 4000.0; 5000.0; 6000.0; 8000.0; 10000.0]
        |> List.collect (fun altitude ->
            samples
            |> Array.mapi (fun sampleIndex sample ->
                pressureAtAltitude altitude sample |> Option.map (fun pressure -> xPosition samples sampleIndex, pressure))
            |> Array.pairwise
            |> Array.choose (fun (left, right) ->
                match left, right with
                | Some(x1, p1), Some(x2, p2) ->
                    Some(line x1 (pressurePosition top p1) x2 (pressurePosition top p2) "#596579" 0.8
                        [attr "stroke-dasharray" "3 3"; attr "data-series" "heightContour"; attr "data-height-m" (formatted altitude)])
                | _ -> None)
            |> Array.toList)

    let private terrainPoints samples top =
        samples
        |> Array.mapi (fun sampleIndex sample ->
            sample.RouteSample.TerrainElevation
            |> Option.map (fun elevation ->
                let pressure = pressureAtAltitude (max 0.0 (float elevation)) sample |> Option.defaultValue maximumPressure
                xPosition samples sampleIndex, pressurePosition top pressure))
        |> Array.choose id
        |> Array.toList

    let private terrainMask bottom points =
        match points with
        | [] -> []
        | _ :: _ ->
            let coordinates = points |> List.map (fun (x, y) -> $"{formatted x},{formatted y}")
            let baseline = [$"{plotRight},{formatted bottom}"; $"{plotLeft},{formatted bottom}"]
            let polygonPoints = String.concat " " (coordinates @ baseline)
            [element "polygon" [attr "points" polygonPoints; attr "fill" "#b8a58a"; attr "fill-opacity" "0.78"; attr "data-series" "terrainMask"] []]

    let private verticalPanel panelIndex (samples: ForecastSample array) (hasProfileData: bool) =
        let top = panelY panelIndex
        let bottom = top + verticalPanelHeight
        let temperatures =
            contourLines samples top "temperatureContour" _.TemperatureC
                [-30.0; -20.0; -10.0; 0.0; 10.0; 20.0; 30.0] temperatureColor 1.5 "" (Some "°C")
        let humidities =
            contourLines samples top "humidityContour" _.RelativeHumidityPercent
                [20.0; 40.0; 60.0; 80.0] (fun _ -> "#D1D5DB") 1.0 "3 2" None
        let humidity = humidityCells samples top bottom
        let heights = heightContours samples top
        let terrain = terrainPoints samples top
        [ element "rect" [attr "x" (formatted plotLeft); attr "y" (formatted top); attr "width" (formatted plotWidth);
                           attr "height" (formatted verticalPanelHeight); attr "fill" "#ffffff"; attr "stroke" "#bbc6d4"] []
          yield! humidity
          yield! pressureLines top
          yield! heights
          yield! temperatures
          yield! humidities
          yield! terrainMask bottom terrain
          yield! (terrain |> List.pairwise |> List.map (fun ((x1, y1), (x2, y2)) ->
              line x1 y1 x2 y2 "#5b4838" 2.0 [attr "data-series" "terrainHeight"]))
          label 18.0 (top + 20.0) "Atmosphere" "#19283b" 14.0 [attr "font-weight" "bold"]
          label 18.0 (top + 39.0) "Pressure (hPa)" "#526174" 12.0 []
          label (plotRight - 225.0) (top + 17.0) "Humidity (%)" "#263548" 10.0 []
          element "rect" [attr "x" (formatted (plotRight - 145.0)); attr "y" (formatted (top + 8.0));
                           attr "width" "120"; attr "height" "12"; attr "fill" "url(#humidity-gradient)";
                           attr "stroke" "#526174"; attr "stroke-width" "0.5"; attr "data-legend" "humidity"] []
          label (plotRight - 145.0) (top + 31.0) "0" "#39495c" 9.0 [attr "text-anchor" "start"]
          label (plotRight - 85.0) (top + 31.0) "50" "#39495c" 9.0 [attr "text-anchor" "middle"]
          label (plotRight - 25.0) (top + 31.0) "100" "#39495c" 9.0 [attr "text-anchor" "end"]
          label (plotLeft + 8.0) (top + 18.0) "Temp isotherms (°C) · height contours (m)" "#39495c" 10.0 []
          if not hasProfileData then
              label ((plotLeft + plotRight) / 2.0) (top + verticalPanelHeight / 2.0) "Atmospheric profile data unavailable" "#718096" 14.0
                  [attr "text-anchor" "middle"; attr "data-series" "vertical-profile-unavailable"] ]
    let private averageSpeed forecast =
        let seconds = float forecast.Duration
        if seconds <= 0.0 then "unavailable"
        else formatted (float forecast.Distance / (seconds / 3600.0))

    type private ChartWindow = {
        StartUtc: DateTimeOffset
        EndUtc: DateTimeOffset
    }

    type private TimeMarkerKind = DepartureMarker | ArrivalMarker

    type private TimeMarker = {
        Label: string
        Series: string
        Color: string
        LabelOffset: float
        TimeAttribute: string
    }

    type private ChartOptions = {
        Title: string
        Description: string
        HeaderDetail: string
        HorizontalAxis: HorizontalAxis
        IncludeTerrain: bool
        IncludeAtmosphere: bool
        WindArrowCount: int option
        DepartureUtc: DateTimeOffset option
        ArrivalUtc: DateTimeOffset option
        ArrivalWindow: ChartWindow option
    }

    let private routeChartOptions (forecast: Forecast) (samples: ForecastSample array) = {
        Title = "Route weather meteogram"
        Description = "Surface weather and terrain along the route, plotted against elapsed travel time and cumulative distance. The wind panel includes the signed wind component along the route: positive values are with travel and negative values are against travel. Precipitation bars distinguish rain and snow using snowfall data or the WMO weather code; unclassified precipitation is gray. Bar heights show total precipitation. Repeated precipitation accumulation intervals are shown once. An optional atmospheric cross-section shows relative humidity shaded from sky blue through white at 75 percent to medium gray, humidity contours, temperature isotherms, height contours, and pressure on the vertical axis."
        HeaderDetail =
            let departure = samples |> Array.tryHead |> Option.map (fun sample -> sample.RouteSample.ArrivalUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)) |> Option.defaultValue "unavailable"
            $"Departure: {departure}    Average speed: {averageSpeed forecast} km/h    Time zone: UTC"
        HorizontalAxis = RouteTravelTime
        IncludeTerrain = true
        IncludeAtmosphere = forecast.Metadata.VerticalProfileHeightReference.IsSome
        WindArrowCount = None
        DepartureUtc = None
        ArrivalUtc = None
        ArrivalWindow = None
    }

    let private pointChartOptions (name: string) (metadata: ProviderMetadata) (routeSamples: ForecastSample list) (pointForecast: PointForecast) (arrivalUtc: DateTimeOffset option) = {
        Title =
            if pointForecast.EndUtc - pointForecast.StartUtc = TimeSpan.FromDays 9.0 then
                $"{name} location · nine-day weather forecast"
            else $"{name} location · weather forecast"
        Description = $"Surface weather forecast for the {name.ToLowerInvariant()} location, limited to the configured provider horizon. Departure and estimated arrival times are marked when they are inside the plotted window. Rain and snow use separate colors when the provider supplies phase data; unclassified precipitation is gray. An atmospheric profile is included when available. Times are UTC."
        HeaderDetail =
            let formatTime (time: DateTimeOffset) = time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
            let start = pointForecast.StartUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            let finish = pointForecast.EndUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            match routeSamples |> List.tryHead, arrivalUtc with
            | None, None -> $"Forecast window: {start}–{finish} UTC"
            | departureSample, arrival ->
                let departure = departureSample |> Option.map (fun sample -> formatTime sample.RouteSample.ArrivalUtc) |> Option.defaultValue "unavailable"
                let arrival = arrival |> Option.map formatTime |> Option.defaultValue "unavailable"
                $"Departure: {departure}    Arrival: {arrival}    Window: {start}–{finish} UTC"
        HorizontalAxis = ForecastDate
        IncludeTerrain = false
        IncludeAtmosphere = metadata.VerticalProfileHeightReference.IsSome
        WindArrowCount =
            (if routeSamples.IsEmpty then pointForecast.Samples else routeSamples)
            |> List.sumBy (fun sample -> if sample.Surface.WindDirectionDegrees.IsSome then 1 else 0)
            |> fun count -> Some((count + 1) / 2)
        DepartureUtc = routeSamples |> List.tryHead |> Option.map (fun sample -> sample.RouteSample.ArrivalUtc)
        ArrivalUtc = arrivalUtc
        ArrivalWindow = Some { StartUtc = pointForecast.StartUtc; EndUtc = pointForecast.EndUtc }
    }

    let private timeMarkerOptions = function
        | DepartureMarker -> {
            Label = "Departure"
            Series = "route-departure"
            Color = "#2563eb"
            LabelOffset = 14.0
            TimeAttribute = "data-departure-utc"
          }
        | ArrivalMarker -> {
            Label = "Arrival"
            Series = "destination-arrival"
            Color = "#c24132"
            LabelOffset = 29.0
            TimeAttribute = "data-arrival-utc"
          }

    let private timeMarker kind timestamp window finalPanelBottom =
        let marker = timeMarkerOptions kind
        match timestamp, window with
        | Some time, Some chart when time >= chart.StartUtc && time <= chart.EndUtc && chart.EndUtc > chart.StartUtc ->
            let ratio = (time.ToUniversalTime() - chart.StartUtc).TotalSeconds / (chart.EndUtc - chart.StartUtc).TotalSeconds
            let x = plotLeft + ratio * plotWidth
            let labelX, anchor = if x > plotRight - 75.0 then x - 6.0, "end" else x + 6.0, "start"
            let utc = time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            [ line x panelTop x finalPanelBottom marker.Color 2.5
                [attr "stroke-dasharray" "7 5"; attr "data-series" marker.Series; attr marker.TimeAttribute utc]
              label labelX (panelTop + marker.LabelOffset) marker.Label marker.Color 11.0
                [attr "text-anchor" anchor; attr "data-series" (marker.Series + "-label"); attr marker.TimeAttribute utc] ]
        | Some time, Some chart ->
            let utc = time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            let windowDescription =
                if chart.EndUtc - chart.StartUtc = TimeSpan.FromDays 9.0 then "this nine-day window"
                else "this provider forecast window"
            [ label plotRight (panelTop - 10.0) ($"{marker.Label} is outside {windowDescription}") "#9b2c20" 11.0
                [attr "text-anchor" "end"; attr "data-series" (marker.Series + "-outside-window"); attr marker.TimeAttribute utc] ]
        | _ -> []

    let private routeTimeMarkers options finalPanelBottom =
        let window = options.ArrivalWindow
        timeMarker DepartureMarker options.DepartureUtc window finalPanelBottom
        @ timeMarker ArrivalMarker options.ArrivalUtc window finalPanelBottom

    let private svgRoot (requestedWidth: int option) (requestedHeight: int option) (metadata: ProviderMetadata) (samples: ForecastSample array) (options: ChartOptions) =
        let ticks = axisTicks samples options.HorizontalAxis
        let verticalDataAvailable = samples |> Array.exists (fun sample -> sample.VerticalProfile.IsSome)
        let verticalRequested = options.IncludeAtmosphere || verticalDataAvailable
        let surfacePanels =
            [temperaturePanel samples; precipitationPanel samples
             windPanel options.WindArrowCount (options.HorizontalAxis = RouteTravelTime) samples]
            @ (if options.IncludeTerrain then [elevationPanel samples] else [])
        let panels =
            surfacePanels
            @ (if verticalRequested then [verticalPanel surfacePanels.Length samples verticalDataAvailable] else [])
        let finalPanelBottom =
            if verticalRequested then panelY surfacePanels.Length + verticalPanelHeight
            else panelY (surfacePanels.Length - 1) + panelHeight
        let tickLabels =
            ticks
            |> List.collect (fun tick ->
                let x = tick.X
                let estimatedWidth = float tick.Label.Length * 6.2
                let anchor =
                    if x - estimatedWidth / 2.0 < plotLeft then "start"
                    elif x + estimatedWidth / 2.0 > plotRight then "end"
                    else "middle"
                [line x (panelY 0) x finalPanelBottom "#edf0f5" 1.0 []
                 label x (finalPanelBottom + 25.0) tick.Label "#39495c" 11.0
                    [attr "text-anchor" anchor
                     attr "data-axis-label" (axisLabelKind options.HorizontalAxis)]])
        let attribution =
            metadata.Attribution
            |> List.distinct
            |> String.concat "; "
        let footerY = finalPanelBottom + 58.0
        let footerSpacing = if verticalRequested then 18.0 else 0.0
        let naturalHeight = footerY + 72.0 + footerSpacing
        let width = requestedWidth |> Option.map float |> Option.defaultValue 1100.0
        let height = requestedHeight |> Option.map float |> Option.defaultValue naturalHeight
        let content =
            [ box (element "title" [attr "id" "meteogram-title"] [text options.Title])
              box (element "desc" [] [text options.Description])
              box (element "rect" [attr "width" "1100"; attr "height" (formatted naturalHeight); attr "fill" "#f7f9fc"] [])
              box (label plotLeft 36.0 options.Title "#17283c" 24.0 [attr "font-weight" "bold"])
              box (label plotLeft 62.0 $"{metadata.Provider} / {metadata.Model}" "#42536a" 14.0 [])
              box (label plotLeft 84.0 options.HeaderDetail "#42536a" 13.0 [])
              box (element "defs" []
                    [element "marker"
                        [attr "id" "wind-arrow"; attr "markerWidth" "7"; attr "markerHeight" "7"; attr "refX" "4"; attr "refY" "3.5"; attr "orient" "auto"]
                        [element "path" [attr "d" "M0,0 L7,3.5 L0,7 Z"; attr "fill" "#19283b"] []]
                     ; element "linearGradient"
                        [attr "id" "humidity-gradient"; attr "x1" "0%"; attr "x2" "100%"; attr "y1" "0%"; attr "y2" "0%"]
                        [element "stop" [attr "offset" "0%"; attr "stop-color" "#00A0E6"] []
                         element "stop" [attr "offset" "75%"; attr "stop-color" "#FFFFFF"] []
                         element "stop" [attr "offset" "100%"; attr "stop-color" "#808080"] []]
                     ])
              yield! (panels |> List.concat |> List.map box)
              yield! (tickLabels |> List.map box)
              yield! (routeTimeMarkers options finalPanelBottom |> List.map box)
              box (label plotLeft footerY $"Elevation: {metadata.ElevationSource} ({metadata.HeightReference})" "#39495c" 12.0 [])
              if verticalRequested then
                  box (label plotLeft (footerY + 18.0) $"Atmospheric height reference: {metadata.VerticalProfileHeightReference |> Option.defaultValue Vertical.heightReference}" "#39495c" 12.0 [])
              box (label plotLeft (footerY + 18.0 + footerSpacing) $"Attribution: {attribution}" "#39495c" 12.0 [])
              box (label plotLeft (footerY + 38.0 + footerSpacing) "Weather values are shown in UTC." "#526174" 11.0 []) ]
        let attributes =
            [ attribute "xmlns" "http://www.w3.org/2000/svg"
              attr "viewBox" $"0 0 1100 {formatted naturalHeight}"
              attr "width" (formatted width); attr "height" (formatted height)
              attr "preserveAspectRatio" "xMidYMid meet"
              attr "font-family" "Arial, Helvetica, sans-serif"
              attr "role" "img"; attr "aria-labelledby" "meteogram-title" ]
            |> List.map box
            |> List.toArray
        XElement(svgNamespace + "svg", Array.append attributes (content |> List.toArray))

    /// Renders the stored forecast into an SVG document; values are supplied as XML nodes so text is escaped.
    let render (forecast: Forecast) =
        let samples = forecast.Samples |> List.toArray
        let document = XDocument(svgRoot None None forecast.Metadata samples (routeChartOptions forecast samples))
        document.ToString(SaveOptions.DisableFormatting)

    /// Renders the provider-horizon forecast and optional atmospheric profile for one route endpoint.
    let renderPoint (name: string) (forecast: Forecast) (pointForecast: PointForecast) (arrivalUtc: DateTimeOffset option) =
        let samples = pointForecast.Samples |> List.toArray
        let options = pointChartOptions name forecast.Metadata forecast.Samples pointForecast arrivalUtc
        XDocument(svgRoot None None forecast.Metadata samples options).ToString(SaveOptions.DisableFormatting)

    /// Renders an individual location chart at the requested dimensions.
    let renderLocation (width: int) (height: int) (metadata: ProviderMetadata) (pointForecast: PointForecast) =
        let samples = pointForecast.Samples |> List.toArray
        let options = pointChartOptions "Selected" metadata [] pointForecast None
        XDocument(svgRoot (Some width) (Some height) metadata samples options).ToString(SaveOptions.DisableFormatting)

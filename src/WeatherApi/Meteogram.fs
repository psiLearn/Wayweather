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

    let private numericRange values =
        match values with
        | [] -> 0.0, 1.0
        | _ ->
            let low = List.min values
            let high = List.max values
            if high > low then
                let padding = (high - low) * 0.12
                low - padding, high + padding
            else
                let padding = max 1.0 (abs high * 0.12)
                low - padding, high + padding

    let private xPosition (samples: ForecastSample array) index =
        let duration = samples |> Array.tryLast |> Option.map (fun sample -> sample.RouteSample.ArrivalUtc - samples[0].RouteSample.ArrivalUtc) |> Option.defaultValue TimeSpan.Zero
        let ratio =
            if duration.TotalSeconds > 0.0 then
                (samples[index].RouteSample.ArrivalUtc - samples[0].RouteSample.ArrivalUtc).TotalSeconds / duration.TotalSeconds
            elif samples.Length = 1 then 0.5
            else float index / float (samples.Length - 1)
        plotLeft + max 0.0 (min 1.0 ratio) * plotWidth

    let private timeTicks (samples: ForecastSample array) (formatLabel: ForecastSample -> string) =
        let count = samples.Length
        let tickCount = min 6 count
        if tickCount = 0 then []
        else
            let candidates =
                [ 0 .. tickCount - 1 ]
                |> List.map (fun tick ->
                    let index =
                        if tickCount = 1 then 0
                        else tick * (count - 1) / (tickCount - 1)
                    let sample = samples[index]
                    index, formatLabel sample)
            let labelBounds ((index, value): int * string) =
                let x = xPosition samples index
                let estimatedWidth = float value.Length * 6.2
                if index = 0 then x, x + estimatedWidth
                elif index = count - 1 then x - estimatedWidth, x
                else x - estimatedWidth / 2.0, x + estimatedWidth / 2.0
            match candidates with
            | [] | [_] -> candidates
            | first :: remaining ->
                match List.rev remaining with
                | [] -> [first]
                | last :: reversedInternal ->
                    let acceptedReversed =
                        List.rev reversedInternal
                        |> List.fold (fun accepted candidate ->
                            match accepted with
                            | previous :: _ ->
                                let _, previousRight = labelBounds previous
                                let candidateLeft, candidateRight = labelBounds candidate
                                let lastLeft, _ = labelBounds last
                                if candidateLeft >= previousRight + 8.0 && candidateRight + 8.0 <= lastLeft then candidate :: accepted
                                else accepted
                            | [] -> [candidate]) [first]
                    List.rev acceptedReversed @ [last]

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

    let private lineSeries samples index title color legendRow (low, high) getter =
        let values = seriesValues getter samples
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
            (fun _ _ -> temperatureNodes @ apparentNodes)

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
                        else Set.add key seen, (index, amount, Some key) :: accumulated
                    | _ -> seen, (index, amount, None) :: accumulated) (Set.empty, [])
        selected |> List.rev

    let private precipitationPanel samples =
        let precipitation = precipitationSamples samples
        let amounts = precipitation |> List.map (fun (_, amount, _) -> amount)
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
            |> List.map (fun (index, amount, interval) ->
                let x = xPosition samples index - slotWidth * 0.28
                let valueY = top + (high - amount) / (high - low) * panelHeight
                let title =
                    match interval with
                    | Some(startUtc, endUtc) -> $"Precipitation {formatted amount} mm, {startUtc:O} to {endUtc:O}"
                    | None -> $"Precipitation {formatted amount} mm"
                element "rect"
                    [attr "x" (formatted x); attr "y" (formatted (min valueY zeroY)); attr "width" (formatted (slotWidth * 0.56))
                     attr "height" (formatted (max 1.0 (abs (zeroY - valueY)))); attr "fill" "#4c8fc4"
                     attr "data-series" "precipitation"; attr "data-value" (precise amount)]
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
        let noData =
            if List.isEmpty amounts && List.isEmpty probabilities then
                [label ((plotLeft + plotRight) / 2.0) (top + panelHeight / 2.0) "No data available" "#718096" 14.0 [attr "text-anchor" "middle"]]
            else []
        [yield! frame; yield! bars; yield! probabilityNodes; yield! noData]

    let private windPanel samples =
        let speedValues = seriesValues (fun sample -> sample.Surface.WindSpeed |> Option.map float) samples |> Array.choose id |> Array.toList
        let gustValues = seriesValues (fun sample -> sample.Surface.WindGusts |> Option.map float) samples |> Array.choose id |> Array.toList
        let range = numericRange (speedValues @ gustValues)
        let speedNodes = lineSeries samples 2 "Wind speed" "#297452" 0 range (fun sample -> sample.Surface.WindSpeed |> Option.map float)
        let gustNodes = lineSeries samples 2 "Gusts" "#7455a1" 1 range (fun sample -> sample.Surface.WindGusts |> Option.map float)
        let top = panelY 2
        let bottom = top + panelHeight
        let directions =
            samples
            |> Array.mapi (fun index sample -> index, sample.Surface.WindDirectionDegrees)
            |> Array.choose (fun (index, direction) ->
                direction |> Option.map (fun degrees ->
                    let x = xPosition samples index
                    let y = bottom - 18.0
                    let rotation = (degrees + 180.0) % 360.0
                    element "line"
                        [attr "x1" (formatted x); attr "y1" (formatted (y + 6.0)); attr "x2" (formatted x); attr "y2" (formatted (y - 6.0))
                         attr "stroke" "#19283b"; attr "stroke-width" "1.8"; attr "marker-end" "url(#wind-arrow)"
                         attr "transform" $"rotate({formatted rotation} {formatted x} {formatted y})"
                         attr "data-series" "windDirection"; attr "data-value" (precise degrees)]
                        [element "title" [] [text $"Wind direction from {formatted degrees} degrees"]]))
            |> Array.toList
        let values = speedValues @ gustValues
        let hasDirection = samples |> Array.exists (fun sample -> sample.Surface.WindDirectionDegrees.IsSome)
        panel 2 "Wind" "m/s; arrows show direction from" values (not (List.isEmpty values) || hasDirection)
            (fun _ _ -> speedNodes @ gustNodes @ directions)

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
            if amount <= 0.5 then
                let segment = amount * 2.0
                int (float low + (float (middle - low) * segment))
            else
                let segment = (amount - 0.5) * 2.0
                int (float middle + (float (high - middle) * segment))
        let red = interpolate 0 255 64
        let green = interpolate 160 255 64
        let blue = interpolate 230 255 64
        $"#{red:X2}{green:X2}{blue:X2}"

    let private minimumPressure = 250.0
    let private maximumPressure = 1050.0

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
                    let previousPressure =
                        if levelIndex = 0 then maximumPressure
                        else levels[levelIndex - 1].PressureHpa |> Option.defaultValue pressure
                    let nextPressure =
                        if levelIndex = levels.Length - 1 then minimumPressure
                        else levels[levelIndex + 1].PressureHpa |> Option.defaultValue pressure
                    let firstBoundary = pressurePosition top ((previousPressure + pressure) / 2.0)
                    let secondBoundary = pressurePosition top ((pressure + nextPressure) / 2.0)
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

    type private ChartOptions = {
        Title: string
        Description: string
        HeaderDetail: string
        AxisLabelKind: string
        FormatAxisLabel: ForecastSample -> string
        IncludeTerrain: bool
        IncludeAtmosphere: bool
        ArrivalUtc: DateTimeOffset option
        ArrivalWindow: ChartWindow option
    }

    let private routeChartOptions (forecast: Forecast) (samples: ForecastSample array) = {
        Title = "Route weather meteogram"
        Description = "Surface weather and terrain along the route, plotted against estimated arrival time in UTC. Repeated precipitation accumulation intervals are shown once. An optional atmospheric cross-section shows relative humidity shaded from sky blue through white at 50 percent to dark gray, humidity contours, temperature isotherms, height contours, and pressure on the vertical axis."
        HeaderDetail =
            let departure = samples |> Array.tryHead |> Option.map (fun sample -> sample.RouteSample.ArrivalUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)) |> Option.defaultValue "unavailable"
            $"Departure: {departure}    Average speed: {averageSpeed forecast} km/h    Time zone: UTC"
        AxisLabelKind = "arrival-distance"
        IncludeTerrain = true
        FormatAxisLabel = fun sample ->
            let timestamp = sample.RouteSample.ArrivalUtc.ToUniversalTime()
            let time = timestamp.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            $"{time}Z / {formatted (float sample.RouteSample.Distance)} km"
        IncludeAtmosphere = forecast.Metadata.VerticalProfileHeightReference.IsSome
        ArrivalUtc = None
        ArrivalWindow = None
    }

    let private pointChartOptions (name: string) (forecast: Forecast) (pointForecast: PointForecast) arrivalUtc = {
        Title = $"{name} location · nine-day weather forecast"
        Description = $"Nine-day surface weather forecast for the {name.ToLowerInvariant()} route endpoint, with an atmospheric profile when available. Times are UTC."
        HeaderDetail =
            let start = pointForecast.StartUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            let finish = pointForecast.EndUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            $"Window: {start}–{finish} UTC"
        AxisLabelKind = "forecast-time"
        IncludeTerrain = false
        FormatAxisLabel = fun sample -> sample.RouteSample.ArrivalUtc.ToUniversalTime().ToString("MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
        IncludeAtmosphere = forecast.Metadata.VerticalProfileHeightReference.IsSome
        ArrivalUtc = arrivalUtc
        ArrivalWindow = Some { StartUtc = pointForecast.StartUtc; EndUtc = pointForecast.EndUtc }
    }

    let private arrivalElements options finalPanelBottom =
        match options.ArrivalUtc, options.ArrivalWindow with
        | Some arrival, Some window when arrival >= window.StartUtc && arrival <= window.EndUtc && window.EndUtc > window.StartUtc ->
            let ratio = (arrival.ToUniversalTime() - window.StartUtc).TotalSeconds / (window.EndUtc - window.StartUtc).TotalSeconds
            let x = plotLeft + ratio * plotWidth
            [ line x panelTop x finalPanelBottom "#c24132" 2.5
                [attr "stroke-dasharray" "7 5"; attr "data-series" "destination-arrival"; attr "data-arrival-utc" (arrival.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))]
              label (min (plotRight - 5.0) (x + 6.0)) (panelTop + 14.0) "Arrival" "#c24132" 11.0
                [attr "data-series" "destination-arrival-label"] ]
        | Some arrival, Some _ ->
            [ label plotRight (panelTop - 10.0) "Arrival is outside this nine-day window" "#9b2c20" 11.0
                [attr "text-anchor" "end"; attr "data-series" "destination-arrival-outside-window"; attr "data-arrival-utc" (arrival.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))] ]
        | _ -> []

    let private svgRoot (forecast: Forecast) (samples: ForecastSample array) (options: ChartOptions) =
        let ticks = timeTicks samples options.FormatAxisLabel
        let verticalDataAvailable = samples |> Array.exists (fun sample -> sample.VerticalProfile.IsSome)
        let verticalRequested = options.IncludeAtmosphere || verticalDataAvailable
        let surfacePanels =
            [temperaturePanel samples; precipitationPanel samples; windPanel samples]
            @ (if options.IncludeTerrain then [elevationPanel samples] else [])
        let panels =
            surfacePanels
            @ (if verticalRequested then [verticalPanel surfacePanels.Length samples verticalDataAvailable] else [])
        let finalPanelBottom =
            if verticalRequested then panelY surfacePanels.Length + verticalPanelHeight
            else panelY (surfacePanels.Length - 1) + panelHeight
        let tickLabels =
            ticks
            |> List.collect (fun (index, value) ->
                let x = xPosition samples index
                let anchor =
                    if index = 0 then "start"
                    elif index = samples.Length - 1 then "end"
                    else "middle"
                [line x (panelY 0) x finalPanelBottom "#edf0f5" 1.0 []
                 label x (finalPanelBottom + 25.0) value "#39495c" 11.0
                    [attr "text-anchor" anchor; attr "data-axis-label" options.AxisLabelKind]])
        let attribution =
            forecast.Metadata.Attribution
            |> List.distinct
            |> String.concat "; "
        let footerY = finalPanelBottom + 58.0
        let footerSpacing = if verticalRequested then 18.0 else 0.0
        let height = footerY + 72.0 + footerSpacing
        let content =
            [ box (element "title" [attr "id" "meteogram-title"] [text options.Title])
              box (element "desc" [] [text options.Description])
              box (element "rect" [attr "width" (formatted 1100.0); attr "height" (formatted height); attr "fill" "#f7f9fc"] [])
              box (label plotLeft 36.0 options.Title "#17283c" 24.0 [attr "font-weight" "bold"])
              box (label plotLeft 62.0 $"{forecast.Metadata.Provider} / {forecast.Metadata.Model}" "#42536a" 14.0 [])
              box (label plotLeft 84.0 options.HeaderDetail "#42536a" 13.0 [])
              box (element "defs" []
                    [element "marker"
                        [attr "id" "wind-arrow"; attr "markerWidth" "7"; attr "markerHeight" "7"; attr "refX" "4"; attr "refY" "3.5"; attr "orient" "auto"]
                        [element "path" [attr "d" "M0,0 L7,3.5 L0,7 Z"; attr "fill" "#19283b"] []]
                     ; element "linearGradient"
                        [attr "id" "humidity-gradient"; attr "x1" "0%"; attr "x2" "100%"; attr "y1" "0%"; attr "y2" "0%"]
                        [element "stop" [attr "offset" "0%"; attr "stop-color" "#00A0E6"] []
                         element "stop" [attr "offset" "50%"; attr "stop-color" "#FFFFFF"] []
                         element "stop" [attr "offset" "100%"; attr "stop-color" "#404040"] []]
                     ])
              yield! (panels |> List.concat |> List.map box)
              yield! (tickLabels |> List.map box)
              yield! (arrivalElements options finalPanelBottom |> List.map box)
              box (label plotLeft footerY $"Elevation: {forecast.Metadata.ElevationSource} ({forecast.Metadata.HeightReference})" "#39495c" 12.0 [])
              if verticalRequested then
                  box (label plotLeft (footerY + 18.0) $"Atmospheric height reference: {forecast.Metadata.VerticalProfileHeightReference |> Option.defaultValue Vertical.heightReference}" "#39495c" 12.0 [])
              box (label plotLeft (footerY + 18.0 + footerSpacing) $"Attribution: {attribution}" "#39495c" 12.0 [])
              box (label plotLeft (footerY + 38.0 + footerSpacing) "Each point represents weather at the estimated arrival time for that route position." "#526174" 11.0 []) ]
        let attributes =
            [ attribute "xmlns" "http://www.w3.org/2000/svg"
              attr "viewBox" $"0 0 1100 {formatted height}"
              attr "width" "1100"; attr "height" (formatted height)
              attr "font-family" "Arial, Helvetica, sans-serif"
              attr "role" "img"; attr "aria-labelledby" "meteogram-title" ]
            |> List.map box
            |> List.toArray
        XElement(svgNamespace + "svg", Array.append attributes (content |> List.toArray))

    /// Renders the stored forecast into an SVG document; values are supplied as XML nodes so text is escaped.
    let render (forecast: Forecast) =
        let samples = forecast.Samples |> List.toArray
        let document = XDocument(svgRoot forecast samples (routeChartOptions forecast samples))
        document.ToString(SaveOptions.DisableFormatting)

    /// Renders the nine-day forecast and optional atmospheric profile for one route endpoint.
    let renderPoint (name: string) (forecast: Forecast) (pointForecast: PointForecast) (arrivalUtc: DateTimeOffset option) =
        let samples = pointForecast.Samples |> List.toArray
        let options = pointChartOptions name forecast pointForecast arrivalUtc
        XDocument(svgRoot forecast samples options).ToString(SaveOptions.DisableFormatting)

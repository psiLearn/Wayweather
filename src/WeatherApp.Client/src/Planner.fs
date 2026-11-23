namespace WeatherApp.Client

open System

type Position = {
    Latitude: float
    Longitude: float
}

module Planner =
    let minimumSpeedKmh = 0.1
    let maximumSpeedKmh = 1000.0

    let private finite value = not (Double.IsNaN value || Double.IsInfinity value)

    let validateRoute (positions: Position list) =
        [
            if positions.Length < 2 then
                yield "Add at least two route points."
            if positions |> List.exists (fun point ->
                not (finite point.Latitude && finite point.Longitude)
                || abs point.Latitude > 90.0
                || abs point.Longitude > 180.0) then
                yield "Route points must have valid latitude and longitude values."
            if positions |> List.distinct |> List.length < 2 then
                yield "Add at least two distinct route points."
        ]

    let removeLastPoint (positions: Position list) =
        positions |> List.truncate (max 0 (positions.Length - 1))

    let reverseRoute (positions: Position list) =
        List.rev positions

    let trySpeed (value: string) =
        let isNumeric =
            not (String.IsNullOrEmpty value)
            && value |> Seq.forall (fun character -> (character >= '0' && character <= '9') || character = '.')
        let hasSingleDecimal = value |> Seq.filter ((=) '.') |> Seq.length <= 1
        match isNumeric && hasSingleDecimal, Double.TryParse(value, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
        | true, (true, speed) when finite speed && speed >= minimumSpeedKmh && speed <= maximumSpeedKmh -> Ok speed
        | _ -> Error $"Enter a speed from {minimumSpeedKmh} to {maximumSpeedKmh} km/h."

    let private tryPart (value: string) start length =
        match Int32.TryParse(value.Substring(start, length)) with
        | true, parsed -> Some parsed
        | _ -> None

    let private floorDivide value divisor =
        let quotient = value / divisor
        if value % divisor < 0 then quotient - 1 else quotient

    let private daysFromCivil year month day =
        let adjustedYear = year - (if month <= 2 then 1 else 0)
        let era = floorDivide adjustedYear 400
        let yearOfEra = adjustedYear - era * 400
        let monthPrime = month + (if month > 2 then -3 else 9)
        let dayOfYear = (153 * monthPrime + 2) / 5 + day - 1
        let dayOfEra = yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear
        era * 146097 + dayOfEra - 719468

    let private civilFromDays days =
        let shifted = days + 719468
        let era = floorDivide shifted 146097
        let dayOfEra = shifted - era * 146097
        let yearOfEra = (dayOfEra - dayOfEra / 1460 + dayOfEra / 36524 - dayOfEra / 146096) / 365
        let year = yearOfEra + era * 400
        let dayOfYear = dayOfEra - (365 * yearOfEra + yearOfEra / 4 - yearOfEra / 100)
        let monthPrime = (5 * dayOfYear + 2) / 153
        let day = dayOfYear - (153 * monthPrime + 2) / 5 + 1
        let month = monthPrime + (if monthPrime < 10 then 3 else -9)
        year + (if month <= 2 then 1 else 0), month, day

    let private daysInMonth year month =
        match month with
        | 2 when year % 4 = 0 && (year % 100 <> 0 || year % 400 = 0) -> 29
        | 2 -> 28
        | 4 | 6 | 9 | 11 -> 30
        | _ -> 31

    let private parseLocalDateTime (value: string) =
        if isNull value || (value.Length <> 16 && value.Length <> 19)
           || value[4] <> '-' || value[7] <> '-' || value[10] <> 'T' || value[13] <> ':'
           || (value.Length = 19 && value[16] <> ':') then
            None
        else
            match tryPart value 0 4, tryPart value 5 2, tryPart value 8 2, tryPart value 11 2, tryPart value 14 2 with
            | Some year, Some month, Some day, Some hour, Some minute ->
                let second = if value.Length = 19 then tryPart value 17 2 else Some 0
                match second with
                | Some second
                    when year >= 1 && year <= 9999
                         && month >= 1 && month <= 12
                         && day >= 1 && day <= daysInMonth year month
                         && hour <= 23 && minute <= 59 && second <= 59 ->
                    Some(year, month, day, hour, minute, second)
                | _ -> None
            | _ -> None

    let toUtcIso (localDateTime: string) (offsetMinutes: int) =
        match parseLocalDateTime localDateTime with
        | None -> Error "Enter a valid departure date and time."
        | Some(year, month, day, hour, minute, second) when abs offsetMinutes > 14 * 60 ->
            Error "The UTC offset must be between -14:00 and +14:00."
        | Some(year, month, day, hour, minute, second) ->
            let utcMinutes = daysFromCivil year month day * 1440 + hour * 60 + minute - offsetMinutes
            let utcDay = floorDivide utcMinutes 1440
            let minuteOfDay = utcMinutes - utcDay * 1440
            let utcYear, utcMonth, utcDate = civilFromDays utcDay
            if utcYear < 1 || utcYear > 9999 then
                Error "The selected offset moves the departure outside the supported date range."
            else
                let utcHour = minuteOfDay / 60
                let utcMinute = minuteOfDay % 60
                Ok(sprintf "%04d-%02d-%02dT%02d:%02d:%02dZ" utcYear utcMonth utcDate utcHour utcMinute second)

    let geoJsonCoordinates (positions: Position list) =
        positions
        |> List.map (fun point -> [| point.Longitude; point.Latitude |])
        |> List.toArray

    let routeLengthKm (positions: Position list) =
        let radians degrees = degrees * Math.PI / 180.0
        let distance a b =
            let latitudeDelta = radians (b.Latitude - a.Latitude)
            let rawLongitudeDelta = b.Longitude - a.Longitude
            let longitudeDelta =
                if rawLongitudeDelta > 180.0 then radians (rawLongitudeDelta - 360.0)
                elif rawLongitudeDelta < -180.0 then radians (rawLongitudeDelta + 360.0)
                else radians rawLongitudeDelta
            let haversine =
                sin (latitudeDelta / 2.0) ** 2.0
                + cos (radians a.Latitude) * cos (radians b.Latitude) * sin (longitudeDelta / 2.0) ** 2.0
            6371.0088 * 2.0 * atan2 (sqrt haversine) (sqrt (1.0 - haversine))
        positions |> List.pairwise |> List.sumBy (fun (a, b) -> distance a b)

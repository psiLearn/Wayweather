namespace WeatherApi

open System
open System.Buffers.Binary
open System.IO
open GribSharp
open GribSharp.Exceptions
open GribSharp.IO
open GribSharp.Sections
open Libaec

module Grib2 =
    type Grid = {
        Ni: int
        Nj: int
        FirstLatitude: float
        FirstLongitude: float
        LastLatitude: float
        LastLongitude: float
        LatitudeIncrement: float
        LongitudeIncrement: float
        ScanMode: byte
    }

    type Field = {
        Discipline: int
        ParameterCategory: int
        ParameterNumber: int
        ParameterName: string
        Units: string
        LevelType: int
        Level: float
        LevelDescription: string
        ReferenceTime: DateTime
        ValidTime: DateTime
        ForecastTime: int
        Grid: Grid
        Values: float option array
    }

    type Message = {
        Discipline: int
        DisciplineName: string
        CenterId: int
        CenterName: string
        Fields: Field list
    }

    type File = { Messages: Message list }

    type ParseError =
        | EmptyInput
        | InvalidSignature
        | UnsupportedEdition of byte
        | InvalidMessage of string
        | UnsupportedTemplate of section: int * template: int
        | NonFiniteDataValue

    let private maximumDecodedGridPoints = 20_000_000L

    let private decodeGrid (grid: GribSharp.Model.Grid) = {
        Ni = grid.Ni
        Nj = grid.Nj
        FirstLatitude = grid.Lat1
        FirstLongitude = grid.Lon1
        LastLatitude = grid.Lat2
        LastLongitude = grid.Lon2
        LatitudeIncrement = grid.Dj
        LongitudeIncrement = grid.Di
        ScanMode = grid.ScanMode
    }

    let private decodeValues (values: single array) =
        if isNull values then Error(InvalidMessage "A decoded field has no values array.")
        elif values |> Array.exists Single.IsInfinity then Error NonFiniteDataValue
        else
            values
            |> Array.map (fun value -> if Single.IsNaN value then None else Some(float value))
            |> Ok

    let private decodeField (field: GribSharp.Model.Grib2Field) =
        decodeValues field.Values
        |> Result.bind (fun values ->
            if isNull field.Grid || values.Length <> field.Grid.PointCount then
                Error(InvalidMessage "A decoded field does not match its grid dimensions.")
            else
                Ok {
                    Discipline = field.Discipline
                    ParameterCategory = field.ParameterCategory
                    ParameterNumber = field.ParameterNumber
                    ParameterName = field.ParameterName
                    Units = field.Units
                    LevelType = field.LevelType
                    Level = field.LevelValue
                    LevelDescription = field.LevelDescription
                    ReferenceTime = field.ReferenceTime
                    ValidTime = field.RepresentedTime
                    ForecastTime = field.ForecastTime
                    Grid = decodeGrid field.Grid
                    Values = values
                })

    let private collectResults results =
        results
        |> List.fold (fun decoded next ->
            match decoded, next with
            | Ok values, Ok value -> Ok(value :: values)
            | Error error, _ -> Error error
            | _, Error error -> Error error) (Ok [])
        |> Result.map List.rev

    let private decodeMessage (message: GribSharp.Model.Grib2Message) =
        if isNull message.Fields || message.Fields.Count = 0 then
            Error(InvalidMessage "A GRIB2 message contains no decoded fields.")
        else
            message.Fields
            |> Seq.map decodeField
            |> Seq.toList
            |> collectResults
            |> Result.map (fun fields -> {
                Discipline = message.Discipline
                DisciplineName = message.DisciplineName
                CenterId = message.CenterId
                CenterName = message.CenterName
                Fields = fields
            })

    let private decodeFile (file: GribSharp.Model.Grib2File) =
        file.Messages
        |> Seq.map decodeMessage
        |> Seq.toList
        |> collectResults
        |> Result.map (fun messages -> { Messages = messages })

    let private sectionPositions (data: byte array) =
        let readLength offset = int (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4)))
        let rec scan offset sections =
            if offset <= data.Length - 4
               && data[offset] = byte '7' && data[offset + 1] = byte '7'
               && data[offset + 2] = byte '7' && data[offset + 3] = byte '7' then
                Ok(offset + 4, sections)
            elif offset < 16 || offset > data.Length - 5 then
                Error(InvalidMessage "A GRIB2 section header is truncated.")
            else
                let length = readLength offset
                if length < 5 || offset > data.Length - length then
                    Error(InvalidMessage "A GRIB2 section length exceeds the available message data.")
                else
                    let number = int data[offset + 4]
                    scan (offset + length) (Map.add number (offset, length) sections)
        scan 16 Map.empty

    let private parsedSection (data: byte array) (offset: int, length: int) (read: Grib2Reader * int64 * uint32 -> 'value) =
        read (Grib2Reader(data, int64 (offset + 5)), int64 length, 0u)

    let private parameterDescription discipline category number =
        match discipline, category, number with
        | 0, 0, 0 -> "Temperature", "K"
        | 0, 1, 1 -> "Relative humidity", "%"
        | 0, 1, 8 -> "Total precipitation", "m"
        | 0, 1, 13 -> "Snowfall water equivalent", "kg/m^2"
        | 0, 1, 193 -> "Total precipitation", "m"
        | 0, 2, 2 -> "U component of wind", "m s-1"
        | 0, 2, 3 -> "V component of wind", "m s-1"
        | 0, 2, 22 -> "Wind speed of gusts", "m s-1"
        | 0, 3, 5 -> "Geopotential height", "gpm"
        | _ -> $"Parameter {discipline}-{category}-{number}", ""

    let private validAecParameters bitsPerSample blockSize referenceSampleInterval compressedLength encodedPointCount gridPointCount =
        bitsPerSample > 0 && bitsPerSample <= 32
        && blockSize >= 8 && blockSize <= 64
        && referenceSampleInterval > 0 && compressedLength > 0
        && encodedPointCount > 0L && encodedPointCount <= maximumDecodedGridPoints
        && encodedPointCount <= gridPointCount

    let private restoreByteOrder bytesPerSample rawValue =
        match bytesPerSample with
        | 1 -> rawValue
        | 2 -> ((rawValue &&& 0xffUL) <<< 8) ||| ((rawValue >>> 8) &&& 0xffUL)
        | 3 -> ((rawValue &&& 0xffUL) <<< 16)
               ||| (rawValue &&& 0xff00UL)
               ||| ((rawValue >>> 16) &&& 0xffUL)
        | _ -> uint64 (BinaryPrimitives.ReverseEndianness(uint32 rawValue))

    let private decodeAecSample bytesPerSample bitsPerSample isMostSignificantByteFirst isSigned rawValue =
        let encoded = if isMostSignificantByteFirst then restoreByteOrder bytesPerSample rawValue else rawValue
        if isSigned && encoded &&& (1UL <<< (bitsPerSample - 1)) <> 0UL then
            int64 (encoded - (1UL <<< bitsPerSample))
        else int64 encoded

    let private decodeAecValues bitsPerSample (flags: AecDataFlags) blockSize referenceSampleInterval
        (compressed: byte array) (representation: DataRepresentationSection) =
        let decoder = AecDecoder(bitsPerSample, flags, blockSize, referenceSampleInterval)
        let encodedValues = decoder.Decode(compressed, compressed.Length, representation.DataPointCount)
        if representation.DataPointCount <= 0 || encodedValues.Length <> representation.DataPointCount then
            Error(InvalidMessage "The CCSDS/AEC decoder returned fewer values than the GRIB2 field declares.")
        else
            let bytesPerSample = decoder.GetDecompressedSampleByteSize(bitsPerSample)
            let isMostSignificantByteFirst = (flags &&& AecDataFlags.AEC_DATA_MSB) <> enum<AecDataFlags> 0
            let isSigned = (flags &&& AecDataFlags.AEC_DATA_SIGNED) <> enum<AecDataFlags> 0
            let scale = Math.Pow(2.0, float representation.BinaryScaleFactor)
                        * Math.Pow(10.0, -float representation.DecimalScaleFactor)
            let values = Array.zeroCreate<single> representation.DataPointCount
            // Libaec's wrapper reads big-endian samples as little-endian integers; restore their numeric order here.
            // Keep this pass allocation-free because GRIB fields can contain over one million values.
            for index in 0 .. values.Length - 1 do
                let signedValue = decodeAecSample bytesPerSample bitsPerSample isMostSignificantByteFirst isSigned (uint64 encodedValues[index])
                values[index] <- float32 (float signedValue * scale + float representation.ReferenceValue)
            Ok values

    let private applyAecBitmap (data: byte array) sections (grid: GribSharp.Model.Grid) values =
        match Map.tryFind 6 sections with
        | None -> Ok values
        | Some bitmapPosition ->
            let bitmap = parsedSection data bitmapPosition BitmapSection.Read
            match bitmap.Indicator with
            | 255 -> Ok values
            | 0 ->
                GribSharp.Sections.BitmapApplier.Apply(values, bitmap, grid.PointCount)
                |> Ok
            | _ -> Error(InvalidMessage "A CCSDS/AEC field references a bitmap from another message.")

    let private makeTemplate42Message (data: byte array) (identification: IdentificationSection)
        (gridSection: GridDefinitionSection) (product: ProductDefinitionSection) (values: single array) =
        if values |> Array.exists Single.IsInfinity then Error NonFiniteDataValue
        else
            let discipline = int data[6]
            let parameterName, units = parameterDescription discipline product.ParameterCategory product.ParameterNumber
            let field: Field = {
                Discipline = discipline
                ParameterCategory = product.ParameterCategory
                ParameterNumber = product.ParameterNumber
                ParameterName = parameterName
                Units = units
                LevelType = product.LevelType
                Level = product.LevelValue
                LevelDescription = $"Level type {product.LevelType}"
                ReferenceTime = identification.ReferenceTime
                ValidTime = identification.ReferenceTime.AddHours(float product.ForecastTime)
                ForecastTime = product.ForecastTime
                Grid = decodeGrid gridSection.Grid
                Values = values |> Array.map (fun value -> if Single.IsNaN value then None else Some(float value))
            }
            let message: Message = {
                Discipline = discipline
                DisciplineName = Enum.GetName(typeof<GribSharp.Model.Discipline>, discipline) |> Option.ofObj |> Option.defaultValue ""
                CenterId = identification.CenterId
                CenterName = ""
                Fields = [field]
            }
            Ok ({ Messages = [message] }: File)

    type private Template42Sections = {
        Identification: int * int
        Grid: int * int
        Product: int * int
        Representation: int * int
        Data: int * int
    }

    let private findTemplate42Sections (data: byte array) sections =
        match Map.tryFind 1 sections, Map.tryFind 3 sections, Map.tryFind 4 sections,
              Map.tryFind 5 sections, Map.tryFind 7 sections with
        | Some identificationPosition, Some gridPosition, Some productPosition,
          Some representationPosition, Some dataPosition ->
            let representationOffset, representationLength = representationPosition
            if representationLength < 11
               || BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(representationOffset + 9, 2)) <> 42us then None
            else Some {
                Identification = identificationPosition
                Grid = gridPosition
                Product = productPosition
                Representation = representationPosition
                Data = dataPosition
            }
        | _ -> None

    let private decodeTemplate42Field (data: byte array) sections (positions: Template42Sections) =
        let identification = parsedSection data positions.Identification IdentificationSection.Read
        let gridSection = parsedSection data positions.Grid GridDefinitionSection.Read
        let product = parsedSection data positions.Product ProductDefinitionSection.Read
        let representation = parsedSection data positions.Representation DataRepresentationSection.Read
        let representationOffset, _ = positions.Representation
        let templateOffset = representationOffset + 11
        let bitsPerSample = int data[templateOffset + 8]
        let flags = enum<AecDataFlags>(int data[templateOffset + 10])
        let blockSize = int data[templateOffset + 11]
        let referenceSampleInterval = int (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(templateOffset + 12, 2)))
        let dataOffset, dataLength = positions.Data
        let compressedLength = dataLength - 5
        let encodedPointCount = int64 representation.DataPointCount
        let gridPointCount = int64 gridSection.Grid.Ni * int64 gridSection.Grid.Nj
        if not (validAecParameters bitsPerSample blockSize referenceSampleInterval compressedLength encodedPointCount gridPointCount) then
            Error(InvalidMessage "The CCSDS/AEC template contains invalid decoder parameters.")
        else
            let compressed = data[dataOffset + 5 .. dataOffset + dataLength - 1]
            match decodeAecValues bitsPerSample flags blockSize referenceSampleInterval compressed representation with
            | Error issue -> Error issue
            | Ok values ->
                applyAecBitmap data sections gridSection.Grid values
                |> Result.bind (makeTemplate42Message data identification gridSection product)

    let private decodeTemplate42Sections (data: byte array) sections =
        match findTemplate42Sections data sections with
        | None -> None
        | Some positions ->
            try Some(decodeTemplate42Field data sections positions)
            with
            | :? ArgumentException as issue -> Some(Error(InvalidMessage issue.Message))
            | :? IOException as issue -> Some(Error(InvalidMessage issue.Message))
            | :? OverflowException as issue -> Some(Error(InvalidMessage issue.Message))
            | :? IndexOutOfRangeException as issue -> Some(Error(InvalidMessage issue.Message))
            | :? AecException as issue -> Some(Error(InvalidMessage issue.Message))

    let private decodeTemplate42 (data: byte array) =
        match sectionPositions data with
        | Error issue -> Some(Error issue)
        | Ok(messageEnd, _) when messageEnd <> data.Length -> None
        | Ok(_, sections) -> decodeTemplate42Sections data sections
    let private validateHeader (data: byte array) =
        if isNull data || data.Length = 0 then Error EmptyInput
        elif data.Length < 16 then Error(InvalidMessage "The input is shorter than a GRIB message header.")
        elif data[0] <> byte 'G' || data[1] <> byte 'R' || data[2] <> byte 'I' || data[3] <> byte 'B' then
            Error InvalidSignature
        elif data[7] <> 2uy then Error(UnsupportedEdition data[7])
        else Ok ()

    let private decodeMessageData (data: byte array) =
        try
            match decodeTemplate42 data with
            | Some result -> result
            | None ->
                let parsed = Grib2Parser.ParseFile data
                match parsed with
                | parsed when parsed.Messages.Count = 0 -> Error(InvalidMessage "The input contains no GRIB2 messages.")
                | parsed -> decodeFile parsed
        with
        | :? GribNotSupportedException as issue -> Error(UnsupportedTemplate(issue.Section, issue.Template))
        | :? GribFormatException as issue -> Error(InvalidMessage issue.Message)
        | :? EndOfStreamException as issue -> Error(InvalidMessage issue.Message)
        | :? ArgumentException as issue -> Error(InvalidMessage issue.Message)
        | :? OverflowException as issue -> Error(InvalidMessage issue.Message)
        | :? IndexOutOfRangeException as issue -> Error(InvalidMessage issue.Message)

    /// Parses one or more concatenated GRIB2 messages from an in-memory file.
    let parseBytes (data: byte array) =
        validateHeader data |> Result.bind (fun () -> decodeMessageData data)

    type private GridPosition = { Row: float; Column: float }

    let private validCoordinates latitude longitude =
        Double.IsFinite latitude && Double.IsFinite longitude
        && abs latitude <= 90.0 && abs longitude <= 180.0

    let private validGridGeometry (grid: Grid) =
        grid.Ni > 0 && grid.Nj > 0
        && Double.IsFinite grid.FirstLatitude && Double.IsFinite grid.LastLatitude
        && Double.IsFinite grid.FirstLongitude && Double.IsFinite grid.LastLongitude
        && Double.IsFinite grid.LatitudeIncrement && Double.IsFinite grid.LongitudeIncrement
        && grid.LatitudeIncrement > 0.0 && grid.LongitudeIncrement > 0.0

    let private hasGridValues (field: Field) =
        int64 field.Values.Length = int64 field.Grid.Ni * int64 field.Grid.Nj

    let private tryGridPosition latitude longitude (field: Field) =
        let grid = field.Grid
        if not (validCoordinates latitude longitude && validGridGeometry grid && hasGridValues field) then None
        else
            let latitudeDirection = if grid.LastLatitude >= grid.FirstLatitude then 1.0 else -1.0
            let longitudeDirection = if grid.ScanMode &&& 0x80uy <> 0uy then -1.0 else 1.0
            let latitudeDelta = (latitude - grid.FirstLatitude) * latitudeDirection
            let longitudeValue = if longitude < 0.0 then longitude + 360.0 else longitude
            let firstLongitude = if grid.FirstLongitude < 0.0 then grid.FirstLongitude + 360.0 else grid.FirstLongitude
            let longitudeDelta =
                if longitudeDirection > 0.0 then (longitudeValue - firstLongitude + 360.0) % 360.0
                else (firstLongitude - longitudeValue + 360.0) % 360.0
            Some {
                Row = latitudeDelta / grid.LatitudeIncrement
                Column = longitudeDelta / grid.LongitudeIncrement
            }

    let private gridValue (field: Field) rowIndex columnIndex =
        let grid = field.Grid
        let scanColumn =
            if grid.ScanMode &&& 0x10uy <> 0uy && rowIndex % 2 = 1 then grid.Ni - 1 - columnIndex
            else columnIndex
        let index =
            if grid.ScanMode &&& 0x20uy <> 0uy then scanColumn * grid.Nj + rowIndex
            else rowIndex * grid.Ni + scanColumn
        field.Values |> Array.tryItem index |> Option.flatten

    let private interpolateGridPosition (field: Field) (position: GridPosition) =
        let grid = field.Grid
        let row = int (Math.Floor position.Row)
        let column = int (Math.Floor position.Column) % grid.Ni
        if position.Row < 0.0 || position.Row > float (grid.Nj - 1) || row < 0 || row >= grid.Nj then None
        else
            let nextRow = min (grid.Nj - 1) (row + 1)
            let nextColumn = (column + 1) % grid.Ni
            let rowFraction = position.Row - float row
            let columnFraction = position.Column - floor position.Column
            let corners = [
                (row, column), (1.0 - rowFraction) * (1.0 - columnFraction)
                (row, nextColumn), (1.0 - rowFraction) * columnFraction
                (nextRow, column), rowFraction * (1.0 - columnFraction)
                (nextRow, nextColumn), rowFraction * columnFraction
            ]
            let weightedValues =
                corners
                |> List.choose (fun ((rowIndex, columnIndex), weight) ->
                    if weight <= 0.0 then None
                    else gridValue field rowIndex columnIndex |> Option.map (fun value -> value, weight))
            let totalWeight = weightedValues |> List.sumBy snd
            if totalWeight <= 0.0 then None
            else
                let interpolated = (weightedValues |> List.sumBy (fun (value, weight) -> value * weight)) / totalWeight
                if Double.IsFinite interpolated then Some interpolated else None

    /// Samples a regular latitude/longitude grid using bilinear interpolation.
    let sampleBilinear (latitude: float) (longitude: float) (field: Field) =
        match tryGridPosition latitude longitude field with
        | None -> None
        | Some position -> interpolateGridPosition field position

    let private nearestGridValue (field: Field) (position: GridPosition) =
        let grid = field.Grid
        let row = int (Math.Round(position.Row, MidpointRounding.AwayFromZero))
        let column = int (Math.Round(position.Column, MidpointRounding.AwayFromZero)) % grid.Ni
        if row < 0 || row >= grid.Nj then None
        else gridValue field row column

    /// Samples a regular latitude/longitude grid at its nearest grid point.
    let sampleNearest (latitude: float) (longitude: float) (field: Field) =
        match tryGridPosition latitude longitude field with
        | None -> None
        | Some position -> nearestGridValue field position


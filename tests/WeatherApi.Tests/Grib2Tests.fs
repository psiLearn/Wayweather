module WeatherApi.Tests.Grib2Tests

open System
open System.Buffers.Binary
open System.IO
open Xunit
open WeatherApi.Grib2

module Grib2Fixture =
    let private byteValue value = byte (value &&& 0xff)

    let private uint16 value = [ byteValue (value >>> 8); byteValue value ]

    let private uint32 value =
        [ byteValue (value >>> 24)
          byteValue (value >>> 16)
          byteValue (value >>> 8)
          byteValue value ]

    let private int32 value = uint32 value

    let private section (number: int) (contents: byte list) =
        [ yield! uint32 (contents.Length + 5)
          yield byte number
          yield! contents ]
        |> List.toArray

    let private section1 =
        section 1 [
            yield! uint16 7
            yield! uint16 0
            yield 2uy
            yield 1uy
            yield 1uy
            yield! uint16 2026
            yield 10uy
            yield 30uy
            yield 0uy
            yield 0uy
            yield 0uy
            yield 0uy
            yield 1uy
        ]

    let private section3 =
        section 3 [
            yield 0uy
            yield! uint32 1
            yield 0uy
            yield 0uy
            yield! uint16 0
            yield 6uy
            yield 0uy
            yield! uint32 0
            yield 0uy
            yield! uint32 0
            yield 0uy
            yield! uint32 0
            yield! uint32 1
            yield! uint32 1
            yield! uint32 0
            yield! uint32 0
            yield! int32 0
            yield! int32 0
            yield 0uy
            yield! int32 0
            yield! int32 0
            yield! uint32 1000000
            yield! uint32 2000000
            yield 0uy
        ]

    let private section4 =
        section 4 [
            yield! uint16 0
            yield! uint16 0
            yield 0uy
            yield 0uy
            yield 2uy
            yield 0uy
            yield 0uy
            yield 0uy
            yield 0uy
            yield 0uy
            yield 1uy
            yield! uint32 6
            yield 100uy
            yield 0uy
            yield! uint32 85000
            yield 255uy
            yield 0uy
            yield! uint32 0
        ]

    let private section5 =
        let referenceValue = BitConverter.GetBytes 280.0f
        if BitConverter.IsLittleEndian then Array.Reverse referenceValue
        section 5 [
            yield! uint32 1
            yield! uint16 0
            yield! referenceValue
            yield! uint16 0
            yield! uint16 0
            yield 0uy
            yield 0uy
        ]

    let bytes =
        let section6 = [| 0uy; 0uy; 0uy; 6uy; 6uy; 255uy |]
        let section7 = [| 0uy; 0uy; 0uy; 5uy; 7uy |]
        let section8 = [| 55uy; 55uy; 55uy; 55uy |]
        let body = Array.concat [ section1; section3; section4; section5; section6; section7; section8 ]
        let totalLength = 16 + body.Length
        Array.concat [
            [| 71uy; 82uy; 73uy; 66uy; 0uy; 0uy; 0uy; 2uy |]
            Array.zeroCreate<byte> 8
            body
        ]
        |> fun message -> BinaryPrimitives.WriteUInt64BigEndian(message.AsSpan(8, 8), uint64 totalLength); message

    let corruptedSection =
        let value = Array.copy bytes
        value[value.Length - 5] <- 0uy
        value

    let unsupportedDataTemplate =
        let value = Array.copy bytes
        let section5Offset = 16 + section1.Length + section3.Length + section4.Length
        value[section5Offset + 9] <- 0uy
        value[section5Offset + 10] <- 99uy
        value

[<Fact>]
let ``parser decodes GRIB2 field metadata grid and constant value`` () =
    match parseBytes Grib2Fixture.bytes with
    | Error error -> failwithf "Expected GRIB2 parse success, received %A" error
    | Ok parsed ->
        let message = Assert.Single parsed.Messages
        let field = Assert.Single message.Fields
        Assert.Equal(0, message.Discipline)
        Assert.Equal("Temperature", field.ParameterName)
        Assert.Equal("K", field.Units)
        Assert.Equal(85000.0, field.Level)
        Assert.Equal(6, field.ForecastTime)
        Assert.Equal(1, field.Grid.Ni)
        Assert.Equal(1, field.Grid.Nj)
        Assert.Equal(2.0, field.Grid.LatitudeIncrement)
        Assert.Equal(1.0, field.Grid.LongitudeIncrement)
        Assert.Equal<float option>(Some 280.0, field.Values[0])
        Assert.Equal<float option>(Some 280.0, sampleBilinear 0.0 0.0 field)

[<Fact>]
let ``GRIB2 samples bilinearly between four surrounding grid cells`` () =
    let field = {
        Discipline = 0
        ParameterCategory = 0
        ParameterNumber = 0
        ParameterName = "Temperature"
        Units = "K"
        LevelType = 1
        Level = 0.0
        LevelDescription = "surface"
        ReferenceTime = DateTime(2026, 10, 30, 0, 0, 0, DateTimeKind.Utc)
        ValidTime = DateTime(2026, 10, 30, 3, 0, 0, DateTimeKind.Utc)
        ForecastTime = 3
        Grid = {
            Ni = 2
            Nj = 2
            FirstLatitude = 0.0
            FirstLongitude = 0.0
            LastLatitude = 1.0
            LastLongitude = 1.0
            LatitudeIncrement = 1.0
            LongitudeIncrement = 1.0
            ScanMode = 0uy
        }
        Values = [| Some 0.0; Some 10.0; Some 20.0; Some 30.0 |]
    }
    Assert.Equal(Some 7.5, sampleBilinear 0.25 0.25 field)
    Assert.Equal(Some 15.0, sampleBilinear 0.5 0.5 field)
    Assert.Equal(None, sampleBilinear 2.0 0.5 field)

[<Fact>]
let ``GRIB2 bilinear sampling renormalizes available cells around missing grid values`` () =
    let field = {
        Discipline = 0
        ParameterCategory = 0
        ParameterNumber = 0
        ParameterName = "Temperature"
        Units = "K"
        LevelType = 1
        Level = 0.0
        LevelDescription = "surface"
        ReferenceTime = DateTime(2026, 10, 30, 0, 0, 0, DateTimeKind.Utc)
        ValidTime = DateTime(2026, 10, 30, 3, 0, 0, DateTimeKind.Utc)
        ForecastTime = 3
        Grid = {
            Ni = 2
            Nj = 2
            FirstLatitude = 0.0
            FirstLongitude = 0.0
            LastLatitude = 1.0
            LastLongitude = 1.0
            LatitudeIncrement = 1.0
            LongitudeIncrement = 1.0
            ScanMode = 0uy
        }
        Values = [| Some 0.0; None; Some 20.0; Some 30.0 |]
    }
    Assert.Equal(Some(50.0 / 3.0), sampleBilinear 0.5 0.5 field)

[<Fact>]
let ``parser reports empty input and unsupported editions`` () =
    Assert.Equal(Error EmptyInput, parseBytes [||])
    let editionOne = Array.copy Grib2Fixture.bytes
    editionOne[7] <- 1uy
    Assert.Equal(Error(UnsupportedEdition 1uy), parseBytes editionOne)

[<Fact>]
let ``parser decodes concatenated GRIB2 messages`` () =
    let messages = Array.concat [ Grib2Fixture.bytes; Grib2Fixture.bytes ]
    match parseBytes messages with
    | Ok parsed -> Assert.Equal(2, parsed.Messages.Length)
    | Error error -> failwithf "Expected both GRIB2 messages, received %A" error

[<Fact>]
let ``parser reports unsupported data representation templates`` () =
    match parseBytes Grib2Fixture.unsupportedDataTemplate with
    | Error(UnsupportedTemplate(5, 99)) -> ()
    | result -> failwithf "Expected an unsupported-template error, received %A" result

[<Fact>]
let ``parser reports invalid signatures and malformed messages`` () =
    let invalidSignature = Array.copy Grib2Fixture.bytes
    invalidSignature[0] <- 0uy
    Assert.Equal(Error InvalidSignature, parseBytes invalidSignature)
    match parseBytes Grib2Fixture.corruptedSection with
    | Error(InvalidMessage _) -> ()
    | result -> failwithf "Expected a typed malformed-message error, received %A" result

[<Fact>]
let ``parser rejects non-finite values decoded from CCSDS AEC`` () =
    let path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ecmwf-2t-20261029-12z-step6.grib2")
    let data = File.ReadAllBytes path
    let mutable offset = 16
    while offset < data.Length - 5 && data[offset + 4] <> 5uy do
        offset <- offset + int (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4)))
    Assert.Equal(5uy, data[offset + 4])
    let templateOffset = offset + 11
    BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(templateOffset, 4), BitConverter.SingleToInt32Bits Single.MaxValue)
    BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(templateOffset + 4, 2), 1024s)
    Assert.Equal(Error NonFiniteDataValue, parseBytes data)

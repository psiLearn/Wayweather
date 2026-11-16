# GRIB2 parsing

`WeatherApi.Grib2.parseBytes` decodes one or more concatenated GRIB edition 2 messages from a byte array. It returns message and field metadata, grid geometry, reference and valid times, forecast lead time, and the decoded values in grid scan order. Grid coordinates and increments are in degrees; values remain in the units declared by each GRIB field. Missing values are represented as `None`.

The parser is backed by [GribSharp](https://www.nuget.org/packages/GribSharp), a managed .NET decoder with its JPEG2000 add-on. CCSDS/AEC template 5.42 is decoded with [Libaec](https://www.nuget.org/packages/Libaec), a BSD-2-Clause .NET binding to native libaec. Data representation templates unsupported by these decoders return `UnsupportedTemplate` rather than producing an empty successful result. Captured ECMWF IFS fields verify the template-5.42 path. The implementation also reports invalid signatures, non-GRIB2 editions, malformed messages, missing decoded values, grid/value count mismatches, and non-finite decoded values through `ParseError`.

Example:

```fsharp
let parsed = System.IO.File.ReadAllBytes "forecast.grib2" |> WeatherApi.Grib2.parseBytes

match parsed with
| Error error -> printfn "Could not parse GRIB2 input: %A" error
| Ok gribFile ->
    for message in gribFile.Messages do
        for field in message.Fields do
            printfn "%s (%s), level %s %g, lead %d h, %d grid points"
                field.ParameterName field.Units field.LevelDescription field.Level
                field.ForecastTime field.Values.Length
```

The parser returns decoded grids and does not select a forecast product. Callers should bound file sizes before loading untrusted GRIB2 data into memory. The ECMWF provider enforces its configured response-size limit while streaming bodies, including responses without a `Content-Length` header. `dotnet test` includes a generated simple-packing fixture and captured ECMWF IFS surface fields plus pressure-level temperature, humidity, geopotential height, and wind. The source URLs, byte ranges, run, forecast step, pressure level, capture time, and CC-BY-4.0 attribution are recorded in `tests/WeatherApi.Tests/Fixtures/ecmwf-manifest.json`.

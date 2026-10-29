module MapView

open System
open Browser.Types
open Fable.Core
open Fable.Core.JsInterop

[<AllowNullLiteral>]
type private LatLng =
    abstract lat: float
    abstract lng: float

[<AllowNullLiteral>]
type private MapClickEvent =
    abstract latlng: LatLng

[<AllowNullLiteral>]
type private LeafletMap =
    abstract getContainer: unit -> HTMLElement
    abstract getCenter: unit -> LatLng
    abstract setView: ResizeArray<float> * int -> LeafletMap
    abstract on: string * (obj -> unit) -> LeafletMap
    abstract invalidateSize: unit -> LeafletMap
    abstract fitBounds: ResizeArray<ResizeArray<float>> * obj -> LeafletMap
    abstract stop: unit -> LeafletMap

[<AllowNullLiteral>]
type private LeafletLayer =
    abstract addTo: obj -> LeafletLayer
    abstract remove: unit -> unit
    abstract bindTooltip: string -> LeafletLayer

[<AllowNullLiteral>]
type private LeafletLayerGroup =
    inherit LeafletLayer
    abstract clearLayers: unit -> unit
    abstract getLayers: unit -> obj array

[<AllowNullLiteral>]
type private Leaflet =
    abstract map: string * obj -> LeafletMap
    abstract tileLayer: string * obj -> LeafletLayer
    abstract layerGroup: unit -> LeafletLayerGroup
    abstract circleMarker: ResizeArray<float> * obj -> LeafletLayer
    abstract polyline: ResizeArray<ResizeArray<float>> * obj -> LeafletLayer
    abstract divIcon: obj -> obj
    abstract marker: ResizeArray<float> * obj -> LeafletLayer

[<AllowNullLiteral>]
type private GeolocationCoordinates =
    abstract latitude: float
    abstract longitude: float

[<AllowNullLiteral>]
type private GeolocationPosition =
    abstract coords: GeolocationCoordinates

[<AllowNullLiteral>]
type private GeolocationError =
    abstract code: int

[<AllowNullLiteral>]
type private Geolocation =
    abstract getCurrentPosition: (GeolocationPosition -> unit) * (GeolocationError -> unit) * obj -> unit

[<AllowNullLiteral>]
type private BrowserNavigator =
    abstract geolocation: Geolocation

[<ImportDefault("leaflet")>]
let private leaflet: Leaflet = jsNative

[<Emit("navigator")>]
let private browserNavigator: BrowserNavigator = jsNative

[<Emit("window.setTimeout($0, $1)")>]
let private setTimeout (callback: unit -> unit) (delay: int) : unit = jsNative

[<Emit("document.addEventListener($0, $1)")>]
let private addDocumentEventListener (eventName: string) (callback: obj -> unit) : unit = jsNative

[<Emit("window.addEventListener($0, $1)")>]
let private addWindowEventListener (eventName: string) (callback: obj -> unit) : unit = jsNative

let mutable private map: LeafletMap = Unchecked.defaultof<LeafletMap>
let mutable private routeLayer: LeafletLayerGroup = Unchecked.defaultof<LeafletLayerGroup>
let mutable private pointAdded: (float -> float -> unit) = fun _ _ -> ()
let mutable private previousRouteCoordinates: float array array = [||]
let mutable private viewportPositioned = false
let mutable private currentPositionMarker: LeafletLayer = Unchecked.defaultof<LeafletLayer>

let private showCurrentPosition latitude longitude =
    if not (isNull (box currentPositionMarker)) then
        currentPositionMarker.remove ()

    currentPositionMarker <-
        leaflet.circleMarker(
            ResizeArray [ latitude; longitude ],
            createObj [ "radius" ==> 8; "color" ==> "#ffffff"; "weight" ==> 3; "fillColor" ==> "#1688ff"
                        "fillOpacity" ==> 1; "bubblingMouseEvents" ==> false ]
        ).addTo(map)

    currentPositionMarker.bindTooltip("Your current position") |> ignore

let private geolocationAvailable () =
    not (isNull (box browserNavigator.geolocation))

let private requestInitialPosition () =
    if geolocationAvailable () then
        browserNavigator.geolocation.getCurrentPosition(
            (fun position ->
                if routeLayer.getLayers().Length = 0 then
                    showCurrentPosition position.coords.latitude position.coords.longitude
                    map.setView(ResizeArray [ position.coords.latitude; position.coords.longitude ], 13) |> ignore
                    pointAdded position.coords.latitude position.coords.longitude),
            ignore,
            createObj [ "enableHighAccuracy" ==> false; "timeout" ==> 8000; "maximumAge" ==> 300000 ]
        )

let mountMap onRoutePointAdded =
    pointAdded <- onRoutePointAdded

    if isNull (box map) then
        map <- leaflet.map("route-map", createObj [ "scrollWheelZoom" ==> true ]).setView(ResizeArray [ 52.52; 13.405 ], 12)

        let container = map.getContainer()
        container.tabIndex <- 0
        container.addEventListener("keydown", fun event ->
            let keyboardEvent = event :?> KeyboardEvent

            if Object.ReferenceEquals(keyboardEvent.target, container) && keyboardEvent.key = "Enter" then
                keyboardEvent.preventDefault ()
                let center = map.getCenter()
                pointAdded center.lat center.lng)

        leaflet.tileLayer(
            "https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png",
            createObj [ "maxZoom" ==> 19
                        "attribution" ==> "&copy; <a href=\"https://www.openstreetmap.org/copyright\">OpenStreetMap contributors</a>" ]
        ).addTo(map) |> ignore

        map.on("click", fun event ->
            let click = unbox<MapClickEvent> event
            pointAdded click.latlng.lat click.latlng.lng) |> ignore

        routeLayer <- leaflet.layerGroup()
        routeLayer.addTo(map) |> ignore
        previousRouteCoordinates <- [||]
        viewportPositioned <- false
        map.on("dragend zoomend", fun _ -> viewportPositioned <- true) |> ignore
        map.on("moveend", fun _ -> viewportPositioned <- true) |> ignore

        let refreshMapSize () = setTimeout (fun () -> map.invalidateSize() |> ignore) 100
        addDocumentEventListener "fullscreenchange" (fun _ -> refreshMapSize ())
        addWindowEventListener "wayweatherfullscreenchange" (fun _ -> refreshMapSize ())
        setTimeout (fun () -> map.invalidateSize() |> ignore) 0
        requestInitialPosition ()

let private leafletPoints (coordinates: float array array) =
    coordinates |> Array.map (fun point -> ResizeArray [ point[1]; point[0] ]) |> ResizeArray

let fitRoute (coordinates: float array array) =
    if not (isNull (box map)) && coordinates.Length > 1 then
        map.stop () |> ignore
        map.fitBounds(leafletPoints coordinates, createObj [ "padding" ==> ResizeArray [ 32; 32 ]; "maxZoom" ==> 15 ]) |> ignore

let updateRoute (coordinates: float array array) =
    if not (isNull (box map)) then
        routeLayer.clearLayers ()

        if coordinates.Length = 0 then
            previousRouteCoordinates <- [||]
        else
            let points = leafletPoints coordinates
            let sameRoute =
                previousRouteCoordinates.Length = coordinates.Length
                && Array.forall2 (=) previousRouteCoordinates coordinates

            leaflet.polyline(points, createObj [ "className" ==> "route-path"; "weight" ==> 4; "opacity" ==> 0.9 ])
                .addTo(routeLayer) |> ignore

            points
            |> Seq.iteri (fun index point ->
                let icon =
                    leaflet.divIcon(
                        createObj [ "className" ==> "route-marker"
                                    "html" ==> $"<span>{index + 1}</span>"
                                    "iconSize" ==> ResizeArray [ 28; 28 ]
                                    "iconAnchor" ==> ResizeArray [ 14; 14 ] ]
                    )

                leaflet.marker(point, createObj [ "icon" ==> icon; "keyboard" ==> true; "title" ==> $"Route point {index + 1}" ])
                    .addTo(routeLayer) |> ignore)

            // Fit an imported or newly completed route once; later edits preserve the user's map view.
            if points.Count > 1 && not sameRoute && previousRouteCoordinates.Length = 0 && not viewportPositioned then
                fitRoute coordinates

            previousRouteCoordinates <- coordinates |> Array.map Array.copy

let locateMap () : Async<unit> =
    async {
        return!
            Async.FromContinuations(fun (resolve, reject, _cancel) ->
                if not (geolocationAvailable ()) then
                    reject (InvalidOperationException "This browser does not provide location access.")
                elif isNull (box map) then
                    reject (InvalidOperationException "The map is not ready yet.")
                else
                    browserNavigator.geolocation.getCurrentPosition(
                        (fun position ->
                            showCurrentPosition position.coords.latitude position.coords.longitude
                            map.setView(ResizeArray [ position.coords.latitude; position.coords.longitude ], 13) |> ignore
                            resolve ()),
                        (fun error ->
                            let message =
                                if error.code = 1 then
                                    "Location permission is blocked by your browser. Allow it in this site's settings (click the location or lock icon), then press My location again."
                                else
                                    "Your current position is unavailable. Try again or check your device location settings."

                            reject (InvalidOperationException message)),
                        createObj [ "enableHighAccuracy" ==> false; "timeout" ==> 8000; "maximumAge" ==> 300000 ]
                    ))
    }

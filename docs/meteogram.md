# Surface meteogram

`Meteogram.render` creates the SVG response for `GET /api/v1/route-forecasts/{id}/meteogram.svg`. The handler reads the same stored `Forecast` returned by the JSON endpoint; it does not fetch providers or recalculate the route. Unknown and expired forecast IDs return the same ProblemDetails 404 as forecast retrieval.

The image contains four aligned surface panels: temperature and apparent temperature in °C; precipitation amount in mm with probability in percent; wind speed and gusts in m/s with arrows for meteorological wind direction; and terrain elevation in metres. Each panel uses the forecast samples. A missing value leaves a gap in its line. Constant-valued series expand their plotted range to remain visible, and absent measurements show a “No data available” message. When `includeVerticalProfile` was requested and temperature data is available, a fifth panel adds the atmospheric temperature cross-section by altitude. Optional cloud cover lightens the temperature cells, and a terrain mask covers the below-ground region.

The horizontal labels show estimated arrival time in UTC and cumulative route distance in kilometres. At most six labels are rendered to keep dense routes readable. Repeated precipitation samples with the same accumulation interval share one bar, so an accumulation is not presented as multiple rainfall totals. Tooltips retain each bar's interval.

The header includes the provider, model, departure time, and average speed. The footer includes the elevation source, terrain height reference, optional atmospheric height-reference approximation, and attribution. Dynamic text is added as XML text nodes so special characters are escaped. The SVG identifies itself as an accessible image with a title and description.

The SVG sets an Arial/Helvetica system font stack matching the browser client, so chart labels remain consistent when viewed as an image or saved independently. In the web app, the chart can be expanded to fullscreen and exited from its in-view control or with Escape.

Renderer tests check XML validity, plotted surface and vertical profile values, terrain masking, constant ranges, missing-value gaps, escaped metadata, precipitation interval deduplication, and readable endpoint and legend placement. The HTTP integration test checks the response content type and parses the returned chart. Representative surface and vertical route charts were rendered in headless Microsoft Edge to verify the panel layouts, legends, terrain mask, and endpoint labels.

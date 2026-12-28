# Unreal Engine runtime

The C++ generator emits Unreal source files. Install the ValIO runtime plugin from its own distribution under the host project's `Plugins/ValIO` and enable it for that project. The generator does not load a plugin from this source directory.

Pair this generator with ValIO 0.2.0 or a compatible later runtime. Regenerate the SDK and rebuild the host project together when changing runtime versions. Generated code uses the runtime request observer, typed Blueprint completion and cancellation hooks. The editor module is only needed for editor tooling.

Use a separate module name and export macro for every generated SDK. Keep each module's public headers and private implementations together. A local validation failure can produce an already completed future. Attach a continuation instead of blocking the game thread. Treat successful HTTP status, successful transport and successful schema conversion as separate checks.

## Response contracts

- The parser checks a completed response's declared headers before selecting the payload. Exact status overrides a range such as `4XX`. The default applies only to remaining statuses. Duplicate scalar headers and malformed values reject the response.
- Existing projects retain the original native constants and Blueprint rule getters by default. To export just one rule set for identical scalar headers, set `options.shareResponseHeaderRules` to `true`. Migrate references from per-operation symbols such as `List_Response200_Header_XTraceId_Pattern` to `ResponseHeader_XTraceId_Pattern` before switching. Both configurations merge identical reads across status codes. The opt-in also shares native scalar validators between operations.
- The private `Rules/*Decoders.h` and `.cpp` files hold shared model decoders and header validators. Regenerate these together with the endpoints. Each parser reports the exact result field and failing check through `ValidationError`. `Response.ToError()` keeps the original HTTP failure.
- Different declared representations can share an HTTP status. Compatible media use the existing field. Other representations have their own reflected slots, for example `Body200AsApplicationOctetStream`. Check the status, content type and validation result before consuming a field. More specific content types take precedence over wildcard declarations. With a single representation an absent content type can be inferred. An explicit conflicting type or profile fails before decoding.
- Set `options.emitHttpTelemetry` to `true` for static operation names and route templates. The generated labels do not contain parameter values, tokens or body content.

Run the [Unreal wire fixture](../../tests/Fixtures/UnrealWire/README.md) to check a generated SDK against the plugin.

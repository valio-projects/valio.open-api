# Sending forms from a generated Godot client

The [HTTP setup](README.md#generated-client) supplies an attached transport and an API client. These examples use the operations in [loopback.yaml](../tests/ValIO.Generators.GDScript.Tests/Runtime/loopback.yaml), generated with models and operation contracts enabled. The generator chooses the form encoding from the request media type. Supply the original values and let the transport encode them once.

## URL-encoded fields

```gdscript
func submit() -> ApiClient.SubmitFormResponse:
    var request := ApiClient.SubmitFormRequest.new()
    request.body = ApiClient.ModelSubmitForm.new()
    request.body.name = "A + B & C"
    request.body.count = 0
    request.body.tags = ["a+b", "北"]
    return await api.submit_form_request(request)
```

The UTF-8 body is `name=A+%2B+B+%26+C&count=0&tags=a%2Bb&tags=%E5%8C%97`. Arrays repeat the key in order. A null value omits the field. An empty string sends `key=`. This encoding accepts text, booleans, integers, finite floats and arrays of those values.

## Multipart uploads

```gdscript
func upload(bytes: PackedByteArray) -> ApiClient.UploadItemResponse:
    var request := ApiClient.UploadItemRequest.new()
    request.body = ApiClient.ModelUploadItemFormModel.new()
    request.body.name = "Фото"
    request.body.file = Transport.Form.File.new("preview.png", bytes, "image/png")
    request.body.tags = ["one", "two"]
    return await api.upload_item_request(request)
```

A plain `PackedByteArray` uses the filename `file.bin` and media type `application/octet-stream`. A file array sends one part per file using the same field name. The transport preserves binary bytes, writes strings as UTF-8 and encodes dictionary parts as JSON. It creates a boundary per request and sets the matching `Content-Type` after middleware runs. The complete upload is assembled in memory.

A missing required file, a non-file value in a declared upload field, a filename containing a path separator or an invalid part header produces `INVALID_REQUEST` before transmission. Use a simple filename and a media type without parameters. Quotes, backslashes and control characters are rejected in multipart names.

## Parameter serialization

| Location | OpenAPI style | Array representation |
| --- | --- | --- |
| Path | `simple` | Individually percent-encoded elements joined by commas |
| Path | `label`, default or `explode: false` | `.a,b` |
| Path | `label`, `explode: true` | `.a.b` |
| Path | `matrix`, default or `explode: false` | `;name=a,b` |
| Path | `matrix`, `explode: true` | `;name=a;name=b` |
| Header | `simple` | Text elements joined by commas |
| Query | `form`, exploded or default | One key per item |
| Query | `form`, `explode: false` | Comma-separated items |
| Query | `spaceDelimited` or `pipeDelimited`, `explode: false` | Items joined by `%20` or `%7C` |

For a scalar `a`, the three path styles produce `a`, `.a` or `;name=a` regardless of `explode`. The client encodes each value before inserting separators and uses the original parameter name for matrix keys. Path values equal to `.` and `..` become `%2E` and `%2E%2E`. Exploded label arrays also escape dots inside an item so that only separators remain literal.

Path, query and header parameters support scalar values and one level of arrays. The generator warns and skips operations with unsupported styles or shapes, including `deepObject` and nested arrays. Form bodies use the default field encodings. The shared IR does not preserve per-field OpenAPI `encoding` overrides.

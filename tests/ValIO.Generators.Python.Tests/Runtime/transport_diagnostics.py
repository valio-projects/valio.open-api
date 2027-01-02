# Executed in the generated package after the shared HTTPX and Pydantic assertions.
async def check_transport_diagnostics():
    from generated.api.transport_diagnostics import ValioCallFailure, valio_failure

    events, requests_seen, replies = [], [], []
    request_id = "13572468-1234-1234-1234-123456789abc"
    response_id = "12345678-4321-4321-4321-fedcba987654"
    trace_id = "0123456789abcdef0123456789abcdef"

    def observe(event):
        events.append(event)
        raise RuntimeError("sensitive observer failure")

    def handle_diagnostic(request):
        requests_seen.append(request)
        result = replies.pop(0)
        if isinstance(result, BaseException):
            raise result
        return result

    async def invoke(operation, *args, **kwargs):
        result = operation(*args, **kwargs)
        return await result if inspect.isawaitable(result) else result

    async def fails(error_type, stage, code, operation, *args):
        try:
            await invoke(operation, *args)
        except error_type as error:
            assert events[-1]["stage"] == stage and events[-1]["code"] == code, events
            detail = valio_failure(error)
            assert isinstance(detail, ValioCallFailure)
            assert {k: v for k, v in detail._asdict().items() if v is not None} == events[-1]
            assert "sensitive" not in repr(detail)
            return error
        raise AssertionError(f"Expected {error_type} from {stage}")

    class BadPath:
        def __str__(self):
            raise ValueError("sensitive path")

    class BrokenResponse(httpx.Response):
        def json(self, **kwargs):
            raise RuntimeError("sensitive custom decoder")

    use_async = sys.argv[1] == "async"
    def remove_id(request):
        request.headers.pop("X-Request-Id", None)
        request.headers.pop("X-Trace-Id", None)

    async def async_remove_id(request):
        remove_id(request)

    async def async_raise(response):
        response.raise_for_status()

    transport = CustomClient(
        base_url="https://sensitive.example", transport=httpx.MockTransport(handle_diagnostic),
        headers={"Authorization": "Bearer sensitive", "X-Response-Id": response_id},
    )
    client = Client(transport, on_valio_diagnostic=observe)
    try:
        await fails(ValueError, "request-validation", "request_validation_failed", client.get_record, None, "sensitive")
        await fails(ValueError, "request-serialization", "request_serialization_failed", client.get_record, BadPath(), request_id)
        assert not requests_seen and len(events) == 2

        replies.append(httpx.Response(200, json=payload, headers={
            "X-Response-Id": response_id, "traceparent": f"00-{trace_id}-1234567890123456-01",
            "Set-Cookie": "sensitive", "X-Request-Id": "sensitive",
        }))
        assert isinstance(await invoke(client.get_record, "sensitive", request_id, paging_limit=8675309), Envelope)
        assert requests_seen[-1].headers["X-Custom-Get"] == "active"
        assert requests_seen[-1].url.params["Paging.Limit"] == "8675309"
        common = {"operationId": "getRecord", "path": "/records/{record-id}", "method": "GET", "requestId": request_id}
        assert events[-2] == {**common, "stage": "transport", "code": "request_sent"}
        assert events[-1] == {
            **common, "stage": "response-receive", "code": "response_received", "status": 200,
            "responseId": response_id, "traceId": trace_id,
        }
        try:
            events[-1]["status"] = 400
        except TypeError:
            pass
        else:
            raise AssertionError("Observer received a mutable diagnostic")

        replies.append(httpx.Response(429, text="sensitive", headers={
            "X-Request-Id": "00000000-0000-0000-0000-000000000000", "X-Trace-Id": "0" * 32,
            "Retry-After": "Sun, 06 Nov 1994 08:49:44 GMT", "Date": "Sun, 06 Nov 1994 08:49:37 GMT",
        }))
        error = await fails(httpx.HTTPStatusError, "http", "http_error", client.error)
        assert error.response.text == "sensitive"
        assert events[-2]["code"] == "response_received"
        assert events[-1] == {
            "operationId": "error", "method": "GET", "path": "/error", "status": 429,
            "retryAfterSeconds": 7, "stage": "http", "code": "http_error",
        }
        replies.append(httpx.Response(200, content=b'{"sensitive":', headers={"Retry-After": "9"}))
        await fails(json.JSONDecodeError, "response-json", "invalid_json", client.list_records)
        assert events[-1]["status"] == 200 and events[-1]["retryAfterSeconds"] == 9

        replies.append(httpx.Response(200, json={"requestId": request_id, "responseId": response_id, "traceId": trace_id,
                                                 "status": "sensitive"}, headers={"Retry-After": "sensitive"}))
        await fails(ValidationError, "response-validation", "response_validation_failed", client.error)
        assert events[-1]["responseId"] == response_id and events[-1]["traceId"] == trace_id
        assert events[-1]["requestId"] == request_id and "retryAfterSeconds" not in events[-1]
        replies.append(BrokenResponse(200, json=payload))
        await fails(RuntimeError, "response-processing", "response_processing_failed", client.error)

        for error, stage, code in (
            (httpx.ConnectError("sensitive"), "transport", "transport_failed"),
            (httpx.ReadTimeout("sensitive"), "transport", "timeout"),
            (httpx.ReadError("sensitive"), "response-receive", "response_receive_failed"),
            (asyncio.CancelledError("sensitive"), "transport", "cancelled"),
        ):
            replies.append(error)
            caught = await fails(type(error), stage, code, client.error)
            assert caught is error and "status" not in events[-1]
            assert events[-2]["code"] == "request_sent"

        replies.append(httpx.Response(204, content=b"sensitive"))
        assert await invoke(client.empty) is None
        assert events[-1]["code"] == "response_received" and events[-1]["status"] == 204
        replies.append(httpx.Response(204))
        await fails(ValueError, "response-validation", "response_validation_failed", client.raw_bytes)
        assert events[-1]["status"] == 204
        for operation, status in ((client.head_result, 200), (client.get_result, 202), (client.get_result, 204),
                                  (client.get_result, 205), (client.get_result, 206)):
            replies.append(httpx.Response(status, headers={"X-Receipt": "ok"}, content=b"sensitive"))
            assert await invoke(operation) is None
            assert [event["code"] for event in events[-2:]] == ["request_sent", "response_received"]
            assert events[-1]["status"] == status
        replies.append(httpx.Response(200, content=b"null"))
        await fails(ValidationError, "response-validation", "response_validation_failed", client.get_result)
        replies.append(httpx.Response(200, text="sensitive"))
        await fails(ValidationError, "response-validation", "response_validation_failed", client.negotiated)
        replies.append(httpx.Response(200, content=b"{", headers={"Content-Type": "application/json"}))
        await fails(json.JSONDecodeError, "response-json", "invalid_json", client.negotiated)
        replies.append(httpx.Response(204))
        await invoke(client.styled_keys, "sensitive", ["sensitive"], ["a.b"], ["x"], "sensitive", ["x", "y"])
        assert events[-1]["path"] == "/styled/{owner-name}/{item-keys}/{labels}/{ids}/{tag}/{groups}"
        transport.headers["X-Trace-Id"] = trace_id
        hook = async_remove_id if use_async else remove_id
        transport.event_hooks["request"].append(hook)
        replies.append(httpx.Response(200, json=payload))
        await invoke(client.get_record, "sensitive", request_id)
        assert "X-Request-Id" not in requests_seen[-1].headers
        assert "requestId" not in events[-1] and "traceId" not in events[-1]
        replies.append(httpx.Response(403))
        await fails(httpx.HTTPStatusError, "http", "http_error", client.get_record, "sensitive", request_id)
        assert "requestId" not in events[-1] and "traceId" not in events[-1]
        assert transport.event_hooks["request"] == [hook]
        transport.event_hooks["response"].append(async_raise if use_async else httpx.Response.raise_for_status)
        replies.append(httpx.Response(503, headers={"X-Response-ID": response_id, "Retry-After": "11"}))
        await fails(httpx.HTTPStatusError, "http", "http_error", client.get_record, "sensitive", request_id)
        assert events[-2]["code"] == "response_received" and events[-1]["status"] == 503
        assert events[-1]["responseId"] == response_id and events[-1]["retryAfterSeconds"] == 11
        assert "requestId" not in events[-1] and "traceId" not in events[-1]
        assert "sensitive" not in repr(events) and "8675309" not in repr(events)
    finally:
        if use_async:
            await transport.aclose()
        else:
            transport.close()


asyncio.run(check_transport_diagnostics())

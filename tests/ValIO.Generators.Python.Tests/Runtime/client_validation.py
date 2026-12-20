# Executed after the shared HTTPX fixture has located the generated Client class.
async def check_validation():
    replies = []
    sent = []

    def reply(request):
        sent.append(request.method)
        return replies.pop(0)

    async def invoke(method, *args, **kwargs):
        result = method(*args, **kwargs)
        return await result if inspect.isawaitable(result) else result

    use_async = sys.argv[1] == "async"
    transport_type = httpx.AsyncClient if use_async else httpx.Client
    transport = transport_type(base_url="https://example.test", transport=httpx.MockTransport(reply))
    client = Client(transport)
    try:
        for operation, args, expected in (
            (client.get_record, (None, "sensitive"), "get_record: path parameter 'record-id' is required."),
            (client.get_record, ("sensitive", None), "get_record: header parameter 'X-Request-Id' is required."),
            (client.save_record, (None,), "save_record: request body is required."),
        ):
            try:
                await invoke(operation, *args)
            except ValueError as error:
                assert str(error) == expected
            else:
                raise AssertionError("Missing required argument was accepted")
        assert sent == []

        replies.append(httpx.Response(200, content=b'{"sensitive":'))
        try:
            await invoke(client.list_records)
        except json.JSONDecodeError as error:
            assert error.__notes__ == ["list_records: expected a valid JSON response body."]
            assert "sensitive" not in str(error)
        else:
            raise AssertionError("Malformed JSON was accepted")

        for operation, invalid in ((client.list_records, ["sensitive"]), (client.error, {"status": "sensitive"})):
            replies.append(httpx.Response(200, json=invalid))
            try:
                await invoke(operation)
            except ValidationError as error:
                assert "sensitive" not in str(error)
                assert "input_value" not in str(error)
            else:
                raise AssertionError("Invalid response shape was accepted")

        replies.append(httpx.Response(205, content=b"not JSON"))
        assert await invoke(client.list_records) is None
    finally:
        if use_async:
            await transport.aclose()
        else:
            transport.close()


asyncio.run(check_validation())

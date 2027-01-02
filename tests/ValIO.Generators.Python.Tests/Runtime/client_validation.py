# Executed after the shared HTTPX fixture has located the generated Client class.
class CustomClient(httpx.AsyncClient if sys.argv[1] == "async" else httpx.Client):
    def get(self, url, **kwargs):
        kwargs.setdefault("headers", {})["X-Custom-Get"] = "active"
        return super().get(url, **kwargs)


async def check_validation():
    from typing import get_type_hints

    replies = []
    sent = []

    def reply(request):
        sent.append(request)
        return replies.pop(0)

    async def invoke(method, *args, **kwargs):
        result = method(*args, **kwargs)
        return await result if inspect.isawaitable(result) else result

    use_async = sys.argv[1] == "async"
    transport = CustomClient(base_url="https://example.test", transport=httpx.MockTransport(reply))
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
        assert sent[-1].headers["X-Custom-Get"] == "active"
        replies.append(httpx.Response(200, content=b"0"))
        assert await invoke(client.get_result) == 0
        replies.append(httpx.Response(200, content=b"null"))
        try:
            await invoke(client.get_result)
        except ValidationError:
            pass
        else:
            raise AssertionError("A bodyless alternate status made a required JSON count nullable")
        for status in (202, 204, 205, 206):
            replies.append(httpx.Response(status, content=b"not JSON", headers={"X-Receipt": "ok"} if status == 206 else {}))
            assert await invoke(client.get_result) is None
        replies.append(httpx.Response(200, content=b"not JSON", headers={"X-Receipt": "ok"}))
        assert await invoke(client.head_result) is None and sent[-1].method == "HEAD"
        assert get_type_hints(client.head_result)["return"] is type(None)
        assert get_type_hints(client.get_result)["return"] == int | None
        for operation, status in ((client.head_result, 200), (client.get_result, 206)):
            replies.append(httpx.Response(status))
            try:
                await invoke(operation)
            except ValueError as error:
                assert "X-Receipt" in str(error)
            else:
                raise AssertionError("A bodyless success skipped required response headers")
        for value, expected in (("a/b +?#%2Fé", b"a%2Fb%20%2B%3F%23%252F%C3%A9"), ("..", b"%2E%2E"), (".", b"%2E")):
            replies.append(httpx.Response(200, json=payload))
            await invoke(client.get_record, value, "request")
            assert sent[-1].url.raw_path == b"/records/" + expected
        replies.append(httpx.Response(204))
        await invoke(client.by_keys, "1/2", ["a,b", "c/d"])
        assert sent[-1].url.raw_path == b"/keys/1%2F2/a%2Cb,c%2Fd"
        replies.append(httpx.Response(204))
        await invoke(client.styled_keys, "team/a", ["a,b", "x?#%"], ["x.y", "a/b"], ["a;b", "x=y"], "p/q", ["m,n", "o"])
        assert sent[-1].url.raw_path == b"/styled/;owner-name=team%2Fa/;item-keys=a%2Cb;item-keys=x%3F%23%25/.x%2Ey.a%2Fb/;ids=a%3Bb,x%3Dy/.p%2Fq/.m%2Cn,o"

        assert get_type_hints(client.negotiated)["return"] == int | str | bytes | None
        replies.append(httpx.Response(200, text="42"))
        count = await invoke(client.negotiated)
        assert type(count) is int and count == 42
        replies.append(httpx.Response(200, content=b'"label"', headers={"Content-Type": "Application/Json; charset=utf-8"}))
        assert await invoke(client.negotiated) == "label"
        replies.append(httpx.Response(200, content=b"\xff", headers={"Content-Type": "application/octet-stream"}))
        assert await invoke(client.negotiated) == b"\xff"
        replies.append(httpx.Response(201, content=b"not a number"))
        assert await invoke(client.negotiated) is None
        for invalid in (httpx.Response(200, text="sensitive"), httpx.Response(200, json=42)):
            replies.append(invalid)
            try:
                await invoke(client.negotiated)
            except ValidationError as error:
                assert "sensitive" not in str(error)
            else:
                raise AssertionError("The negotiated reader accepted a different representation's payload")

        replies.append(httpx.Response(200, text="unquoted café"))
        assert await invoke(client.plain_text, "café") == "unquoted café"
        assert sent[-1].content == "café".encode() and sent[-1].headers["Content-Type"] == "text/plain"
        replies.append(httpx.Response(201))
        assert await invoke(client.plain_text, "x") is None
        replies.append(httpx.Response(200, content=b"\x00\xff"))
        assert await invoke(client.raw_bytes, b"\xfe\x01") == b"\x00\xff"
        assert sent[-1].content == b"\xfe\x01" and sent[-1].headers["Content-Type"] == "application/octet-stream"
        replies.append(httpx.Response(204, headers={"X-Receipt": "ok"}))
        assert await invoke(client.raw_bytes) is None
        assert sent[-1].content == b"" and "Content-Type" not in sent[-1].headers
        replies.append(httpx.Response(204))
        try:
            await invoke(client.raw_bytes)
        except ValueError as error:
            assert "X-Receipt" in str(error)
        else:
            raise AssertionError("A required response header was missing")
        replies.append(httpx.Response(204))
        assert await invoke(client.nullable, None) is None
        assert sent[-1].content == b"null" and sent[-1].headers["Content-Type"] == "application/json"
        replies.append(httpx.Response(204))
        assert await invoke(client.filters, x_value=0, ids=[1, 2], tags=["a", "b"], x_flags=[True, False]) is None
        assert sent[-1].headers["X-Flags"] == "true,false" and sent[-1].headers["X-Value"] == "0"
        assert sent[-1].url.params.get_list("ids") == ["1,2"] and sent[-1].url.params.get_list("tags") == ["a", "b"]
        replies.append(httpx.Response(204))
        assert await invoke(client.filters, x_value=0) is None
        assert "X-Flags" not in sent[-1].headers and not sent[-1].url.query
    finally:
        if use_async:
            await transport.aclose()
        else:
            transport.close()


asyncio.run(check_validation())

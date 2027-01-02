import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

private final class StubProtocol: URLProtocol, @unchecked Sendable {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        let url = request.url!
        let scenario = url.lastPathComponent
        let explicit = "bbbbbbbb-1111-2222-3333-cccccccccccc"
        if request.value(forHTTPHeaderField: "X-Request-ID") == explicit || url.path.hasPrefix("/v1/") {
            precondition(request.value(forHTTPHeaderField: "X-Request-ID") == explicit)
            precondition(url.query == nil && url.fragment == nil)
            precondition(url.absoluteString == "https://private-host.invalid/v1/entries/a%2Fb%252F%3F%20%23%C3%A9")
        }
        let failures: [String: URLError.Code] = [
            "timeout": .timedOut, "cancel": .cancelled, "offline": .notConnectedToInternet,
            "receive": .cannotParseResponse
        ]
        if let code = failures[scenario] {
            client?.urlProtocol(self, didFailWithError: URLError(code))
            return
        }

        var headers = [
            "X-Request-ID": "00000000-0000-0000-0000-000000000000",
            "X-Response-ID": "private-response-header",
            "X-Trace-ID": "00000000000000000000000000000000",
            "Traceparent": "00-0123456789abcdef0123456789abcdef-1234567890abcdef-01",
            "Retry-After": scenario == "limit" ? "5" : "private-retry",
            "Set-Cookie": "private-cookie"
        ]
        let empty = scenario == "ping" || scenario == "batch-end" || (scenario == "maybe" && url.query == nil)
        var status = scenario == "limit" ? 429 : empty ? 204 : 200
        var bytes = Data()
        switch scenario {
        case "batch-end":
            if url.absoluteString.contains("/batch/a%2Fb/") {
                precondition(url.absoluteString ==
                    "https://private-host.invalid/batch/a%2Fb/part-a%2Cb,%2F%3F%23%25,%C3%A9/x.blue.red/y;codes=2;codes=5/batch-end")
            } else {
                let labels = url.path.hasPrefix("/batch/dotted/") ? "dotted/part-a.b/x.a%2Eb.c" : "plain/part-a.b/x.a.b.c"
                precondition(url.absoluteString ==
                    "https://private-host.invalid/batch/" + labels + "/y;codes=2;codes=5/batch-end")
            }
        case "encoded-data":
            let empty = url.absoluteString == "https://private-host.invalid/nullable/empty/encoded-data"
            precondition(empty || url.absoluteString == "https://private-host.invalid/nullable/a%2Fb/encoded-data")
            headers["Content-Type"] = "application/json"
            bytes = Data((empty ? "null" : "\"AAH/\"").utf8)
        case "range", "typed-range":
            status = Int(url.query!.dropFirst("code=".count))!
            if status == 200 || status == 201 { bytes = Data("42".utf8) }
        case "upload":
            precondition(request.value(forHTTPHeaderField: "X-Upload-ID") == "private-upload")
            precondition(request.value(forHTTPHeaderField: "Content-Type") == "application/octet-stream")
            precondition(request.httpBody == Data([0, 65, 255]))
            headers["Content-Type"] = "application/octet-stream"
            bytes = Data([255, 0, 65])
        case "plain":
            headers["Content-Type"] = "text/plain; charset=utf-8"
            if let body = request.httpBody {
                precondition(request.value(forHTTPHeaderField: "Content-Type") == "text/plain; charset=utf-8")
                precondition(body == Data("plain ✓".utf8))
                bytes = body
            } else {
                precondition(request.value(forHTTPHeaderField: "Content-Type") == nil)
            }
        case "maybe":
            if let query = url.query {
                precondition(query == "mode=zero" || query == "mode=invalid")
                bytes = Data((query == "mode=zero" ? "0" : "null").utf8)
            }
        default: break
        }
        let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1", headerFields: headers)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        let body: String
        switch scenario {
        case "broken": body = "{private-body"
        case "wrong": body = #"{"id":"private-id","nested":{"responseId":"99999999-9999-9999-9999-999999999999"}}"#
        case "empty", "ping", "maybe", "upload", "plain", "batch-end", "range", "typed-range", "encoded-data": body = ""
        default:
            body = #"{"id":1,"label":"private-label","score":1,"active":true,"tags":[],"responseId":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}"#
        }
        client?.urlProtocol(self, didLoad: body.isEmpty ? bytes : Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }
}

private final class Events: @unchecked Sendable {
    private let lock = NSLock()
    private var values: [ValioCallDiagnostic] = []

    func record(_ event: ValioCallDiagnostic) {
        lock.lock()
        defer { lock.unlock() }
        precondition(!String(describing: event).contains("private-"))
        values.append(event)
    }

    func take() -> [ValioCallDiagnostic] {
        lock.lock()
        defer { lock.unlock() }
        defer { values.removeAll() }
        return values
    }
}

@main
struct DiagnosticContract {
    static func main() async throws {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [StubProtocol.self]
        let requestId = "11111111-2222-3333-4444-555555555555"
        configuration.httpAdditionalHeaders = ["X-Request-ID": requestId, "Authorization": "private-auth"]
        let session = URLSession(configuration: configuration)
        defer { session.invalidateAndCancel() }
        let baseURL = URL(string: "https://private-host.invalid")!
        let events = Events()
        let observer: ValioDiagnosticObserver = { event in
            events.record(event)
            throw URLError(.unknown)
        }
        let client = EntriesApi(session: session, baseURL: baseURL, onValioDiagnostic: observer)
        let entry = try await client.getEntry(entryId: "private-path", queryValue: "private-query")
        precondition(entry.label == "private-label")
        let success = events.take()
        precondition(success.map(\.code) == ["request_sent", "response_received"])
        precondition(success.allSatisfy { $0.operationId == "getEntry" && $0.method == "GET" && $0.path == "/entries/{entry-id}" })
        precondition(success[0].requestId == requestId && success[0].status == nil && success[0].responseId == nil)
        precondition(success[1].requestId == requestId && success[1].status == 200 && success[1].retryAfterSeconds == nil)
        precondition(success[1].traceId == "0123456789abcdef0123456789abcdef")
        precondition(success[1].responseId == "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")

        let explicit = "bbbbbbbb-1111-2222-3333-cccccccccccc"
        let prefixed = EntriesApi(session: session, baseURL: baseURL.appendingPathComponent("v1"), onValioDiagnostic: observer)
        _ = try await prefixed.getEntry(entryId: "a/b%2F? #é", xRequestId: explicit)
        let encoded = events.take()
        precondition(encoded.count == 2 && encoded.allSatisfy { $0.requestId == explicit && $0.path == "/entries/{entry-id}" })
        try await client.batch(owner: "a/b", items: ["a,b", "/?#%", "é"], labels: ["blue", "red"], codes: [2, 5])
        precondition(events.take().map(\.status) == [nil, 204])
        try await client.batch(owner: "dotted", items: ["a.b"], labels: ["a.b", "c"], codes: [2, 5])
        try await client.batch(owner: "plain", items: ["a.b"], labels: ["a", "b", "c"], codes: [2, 5])
        precondition(events.take().map(\.status) == [nil, 204, nil, 204])
        let decoded = try await client.encodedData(components: "a/b")
        let missing = try await client.encodedData(components: "empty")
        precondition(decoded == Data([0, 1, 255]) && missing == nil)
        precondition(events.take().map(\.status) == [nil, 200, nil, 200])
        for code in [200, 201, 202, 204, 205] {
            let expected: Int? = code == 200 || code == 201 ? 42 : nil
            let explicitType = try await client.range(code: code)
            let fallbackType = try await client.typedRange(code: code)
            precondition(explicitType == expected && fallbackType == expected)
            precondition(events.take().map(\.status) == [nil, code, nil, code])
        }
        let uploaded = try await client.upload(body: Data([0, 65, 255]), xUploadId: "private-upload")
        precondition(uploaded == Data([255, 0, 65]))
        precondition(events.take().map(\.code) == ["request_sent", "response_received"])
        let text = try await client.plain(body: "plain ✓")
        let blank = try await client.plain()
        precondition(text == "plain ✓" && blank.isEmpty)
        precondition(events.take().count == 4)
        let absent = try await client.maybe()
        let zero = try await client.maybe(mode: "zero")
        precondition(absent == nil && zero == 0)
        precondition(events.take().map(\.status) == [nil, 204, nil, 200])
        do {
            _ = try await client.maybe(mode: "invalid")
            fatalError("A bodyless status must not make the 200 payload nullable")
        } catch is DecodingError {
            precondition(events.take().last?.code == "response_validation_failed")
        }

        let writes = WritesApi(session: session, baseURL: baseURL, onValioDiagnostic: observer)
        do {
            try await writes.writeAsync(body: Double.nan)
            fatalError("Expected the default encoder to reject nonfinite numbers")
        } catch is EncodingError {
            precondition(events.take().map(\.code) == ["request_serialization_failed"])
        }

        for (scenario, reason, native) in [
            ("x", "request_validation_failed", URLError.Code.badURL),
            ("timeout", "timeout", .timedOut),
            ("cancel", "cancelled", .cancelled),
            ("offline", "transport_failed", .notConnectedToInternet),
            ("receive", "response_receive_failed", .cannotParseResponse),
            ("limit", "http_error", .badServerResponse)
        ] {
            do {
                _ = try await client.getEntry(entryId: scenario)
                fatalError("Expected a native request error")
            } catch let error as URLError {
                precondition(error.code == native)
            }
            let failure = events.take()
            precondition(failure.last?.code == reason)
            if scenario == "limit" {
                precondition(failure.map(\.code) == ["request_sent", "response_received", "http_error"])
                precondition(failure.last?.status == 429 && failure.last?.retryAfterSeconds == 5)
            } else {
                precondition(failure.last?.status == nil && failure.last?.responseId == nil)
                precondition(failure.count == (scenario == "x" ? 1 : 2))
            }
        }

        for scenario in ["broken", "empty", "wrong"] {
            do {
                _ = try await client.getEntry(entryId: scenario)
                fatalError("Expected a decoding failure")
            } catch is DecodingError {
                let failure = events.take()
                let reason = scenario == "wrong" ? "response_validation_failed" : "invalid_json"
                precondition(failure.map(\.code) == ["request_sent", "response_received", reason])
                precondition(failure.last?.status == 200 && failure.last?.responseId == nil)
            }
        }
        try await client.ping()
        let empty = events.take()
        precondition(empty.map(\.code) == ["request_sent", "response_received"])
        precondition(empty.last?.status == 204)
    }
}

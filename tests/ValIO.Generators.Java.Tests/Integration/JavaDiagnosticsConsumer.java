import com.example.generated.api.EntriesApi;
import com.example.generated.api.ValioCallDiagnostic;
import com.example.generated.api.ValioCallException;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.fasterxml.jackson.databind.exc.InvalidDefinitionException;
import java.io.IOException;
import java.io.InputStream;
import java.net.SocketTimeoutException;
import java.util.ArrayList;
import java.util.List;
import okhttp3.Call;
import okhttp3.HttpUrl;
import okhttp3.MediaType;
import okhttp3.OkHttpClient;
import okhttp3.Protocol;
import okhttp3.Response;
import okhttp3.ResponseBody;
import okio.Buffer;
import okio.BufferedSource;
import okio.Okio;
import okio.Source;
import okio.Timeout;

/** Runs against generated sources and a real OkHttp interceptor, without external traffic. */
public final class JavaDiagnosticsConsumer {
    private static final String REQUEST = "ab0ddac3-4f90-4688-9d11-5544cc898281";
    private static final String RESPONSE = "a477fda6-dc3a-4541-907a-f3c5200bdfeb";
    private static final String TRACE = "1234567890abcdef1234567890abcdef";
    private static final List<ValioCallDiagnostic> events = new ArrayList<>();

    private JavaDiagnosticsConsumer() { }

    private static ResponseBody interruptedBody() {
        return new ResponseBody() {
            private final BufferedSource source = Okio.buffer(new Source() {
                @Override public long read(Buffer sink, long byteCount) throws IOException {
                    throw new IOException("private stream failure");
                }
                @Override public Timeout timeout() { return Timeout.NONE; }
                @Override public void close() { }
            });

            @Override public BufferedSource source() { return source; }
            @Override public MediaType contentType() { return MediaType.get("application/json"); }
            @Override public long contentLength() { return -1L; }
        };
    }

    private static void check(boolean condition) {
        if (!condition) throw new AssertionError(events);
    }

    @FunctionalInterface
    private interface Operation {
        void run() throws IOException;
    }

    private static Exception failure(Operation operation, String stage, String code, int count) {
        events.clear();
        try {
            operation.run();
            throw new AssertionError("Expected failure");
        } catch (Exception error) {
            check(events.size() == count);
            check(events.getLast().stage().equals(stage) && events.getLast().code().equals(code));
            check(!events.toString().contains("private"));
            if (!code.equals("cancelled")) {
                var diagnostic = switch (error) {
                    case ValioCallException io -> io.diagnostic();
                    case ValioCallException.InvalidRequest invalid -> invalid.diagnostic();
                    case ValioCallException.Timeout timeout -> timeout.diagnostic();
                    default -> throw new AssertionError(error);
                };
                check(diagnostic == events.getLast() && error.getCause() != null);
                check(!error.toString().contains("private"));
            }
            return error;
        }
    }

    public static void main(String[] args) throws Exception {
        IOException disconnected = new IOException("private network data");
        var http = new OkHttpClient.Builder().addInterceptor(chain -> {
            var request = chain.request();
            String mode = request.url().pathSegments().getLast();
            if (request.url().encodedPath().startsWith("/labels/")) {
                check(request.url().encodedPath().equals(request.url().uri().getRawPath()));
                mode = "labels";
            }
            if (mode.equals("plain") || mode.equals("quoted") || mode.equals("body-probe")) {
                check(request.body() == null && request.method().equals(mode.equals("body-probe") ? "HEAD" : "GET"));
            }
            if (request.url().encodedPath().startsWith("/segments/")) {
                boolean empty = request.url().pathSegments().get(1).equals("accepted");
                var part = "a%2Fb%3F%23%25,x%20y%2C%2B~";
                var id = empty ? "accepted" : "a%2Fb%3F%23%25";
                check(request.url().encodedPath().equals("/segments/" + id + "/" + part + "/" + part + "-z%2F%23%25"));
                check(request.url().query() == null && request.url().fragment() == null);
                mode = empty ? "accepted" : "segments";
            }
            if (mode.equals("a/b")) {
                check(request.url().encodedPath().equalsIgnoreCase("/wire/a%2Fb"));
                check(request.url().queryParameterValues("tag.value").equals(List.of("private & first", "private+second")));
                check("one|two".equals(request.url().queryParameter("mode")));
                check(REQUEST.equals(request.header("X-Request-ID")));
            }
            if (mode.equals("nothing") || mode.equals("reset")) {
                check(request.url().query() == null && request.header("X-Request-ID") == null);
            }
            if (mode.equals("optional") || mode.equals("nullable")) {
                var buffer = new Buffer();
                request.body().writeTo(buffer);
                check(buffer.readUtf8().equals(mode.equals("optional") ? "" : "null"));
            }
            if (mode.equals("timeout")) throw new SocketTimeoutException("private timeout");
            if (mode.equals("offline")) throw disconnected;
            if (mode.equals("cancel")) {
                chain.call().cancel();
                throw new IOException("private cancellation");
            }
            String payload = switch (mode) {
                case "labels" -> request.url().uri().getRawPath();
                case "plain" -> "two words";
                case "quoted" -> "\"two words\"";
                case "body-probe" -> "";
                case "nothing", "reset", "optional", "nullable", "accepted" -> "";
                case "syntax" -> "private invalid JSON";
                case "shape" -> "[]";
                case "missing" -> "null";
                case "busy" -> "private rejection";
                default -> "{\"id\":7,\"label\":\"private payload\",\"score\":1.5,\"active\":true,\"tags\":[]}";
            };
            boolean busy = mode.equals("busy");
            int status = switch (mode) {
                case "nothing", "optional", "nullable" -> 204;
                case "reset" -> 205;
                case "accepted" -> 202;
                case "busy" -> 429;
                default -> 200;
            };
            var contentType = mode.equals("labels") || mode.equals("plain") ? "text/plain" : "application/json";
            return new Response.Builder().request(request).protocol(Protocol.HTTP_1_1)
                .message("private message").code(status)
                .header("Content-Type", contentType)
                .header("X-Response-ID", busy ? RESPONSE : "private identifier")
                .header("X-Trace-ID", "00000000000000000000000000000000")
                .header("traceparent", "00-" + TRACE + "-0123456789abcdef-01")
                .header("Date", "Sun, 06 Nov 1994 08:49:37 GMT")
                .header("Retry-After", busy ? "Sun, 06 Nov 1994 08:50:07 GMT" : "private delay")
                .body(mode.equals("interrupted") || mode.equals("accepted") ? interruptedBody() :
                    ResponseBody.create(payload, MediaType.get(contentType))).build();
        }).build();
        var url = HttpUrl.get("https://private.invalid/");
        var client = new EntriesApi(http, url, new ObjectMapper(), event -> {
            events.add(event);
            throw new IllegalStateException("private observer failure");
        });
        check(client.getEntry("private path", "private query", "private header").id() == 7);
        check(events.size() == 2 && !events.toString().contains("private"));
        var sent = events.getFirst();
        check(sent.code().equals("request_sent") && sent.status() == null && sent.requestId() == null);
        check(sent.operationId().equals("getEntry") && sent.path().equals("/entries/{entry-id}") && sent.method().equals("GET"));
        var received = events.getLast();
        check(received.code().equals("response_received") && received.status() == 200);
        check(received.responseId() == null && received.retryAfterSeconds() == null && TRACE.equals(received.traceId()));
        events.clear();
        check(client.wire("a/b", List.of("private & first", "private+second"), List.of("one", "two"), REQUEST).id() == 7);
        check(events.size() == 2 && !events.toString().contains("private"));
        check(events.getFirst().path().equals("/wire/{entry-id}") && REQUEST.equals(events.getFirst().requestId()));
        check(client.wire("nothing", null, null, null) == null && events.getLast().status() == 204);
        check(client.wire("reset", null, null, null) == null && events.getLast().status() == 205);
        client.optional(null);
        client.nullable(null);
        check(events.size() == 10 && events.getLast().status() == 204);
        events.clear();
        var keys = List.of("a/b?#%", "x y,+~");
        check(client.segments("a/b?#%", keys, "z/#%").id() == 7);
        check(client.segments("accepted", keys, "z/#%") == null && events.getLast().status() == 202);
        check(events.size() == 4 && events.getLast().path().equals("/segments/{id}/{keys}/{keys}-{suffix}"));
        check(client.compound("noth", "ing") == null && events.getLast().status() == 204);
        check(failure(() -> client.compound(".", "."), "request-validation", "request_validation_failed", 1)
            instanceof ValioCallException.InvalidRequest);
        check(failure(() -> client.segments("abc", List.of(".."), "tail"), "request-validation", "request_validation_failed", 1)
            instanceof ValioCallException.InvalidRequest);
        var prices = List.of(1.25, -0.5);
        check(client.labels(List.of("a.b", "c"), prices).equals("/labels/.a%2Eb.c/.1%2E25.-0%2E5"));
        check(client.labels(List.of("a", "b", "c"), prices).equals("/labels/.a.b.c/.1%2E25.-0%2E5"));
        check(client.labels(List.of("a%2Eb", "c"), prices).equals("/labels/.a%252Eb.c/.1%2E25.-0%2E5"));
        check(failure(() -> client.labels(List.of("."), prices), "request-validation", "request_validation_failed", 1)
            instanceof ValioCallException.InvalidRequest);
        check(client.readMedia("plain", null).equals("two words"));
        check(client.readMedia("quoted", null).equals("two words"));
        client.bodyProbe(null);
        check(failure(() -> client.readMedia("plain", "private body"), "request-validation", "request_validation_failed", 1)
            .getCause().getMessage().contains("readMedia"));
        check(failure(() -> client.bodyProbe("private body"), "request-validation", "request_validation_failed", 1)
            .getCause().getMessage().contains("bodyProbe"));
        System.out.println("PASS OkHttp raw labels /labels/.a%2Eb.c/.1%2E25.-0%2E5, text/JSON selection and GET/HEAD body guards");
        var encodeFailure = new IllegalStateException("private encoder configuration");
        var invalidWriter = new ObjectMapper() {
            @Override public byte[] writeValueAsBytes(Object value) { throw encodeFailure; }
        };
        var writing = new EntriesApi(http, url, invalidWriter, events::add);
        check(failure(() -> writing.optional("private input"), "request-serialization", "request_serialization_failed", 1)
            .getCause() == encodeFailure);
        check(events.getLast().kind() == ValioCallDiagnostic.Code.REQUEST_SERIALIZATION_FAILED);
        check(failure(() -> client.getEntry(null, null, null), "request-validation", "request_validation_failed", 1)
            instanceof ValioCallException.InvalidRequest);
        check(failure(() -> client.getEntry("x", null, "private\nheader"), "request-validation", "request_validation_failed", 1)
            .getCause() instanceof IllegalArgumentException);
        check(failure(() -> client.getEntry("..", null, null), "request-validation", "request_validation_failed", 1)
            instanceof ValioCallException.InvalidRequest);
        check(failure(() -> client.slow(Call::cancel), "transport", "cancelled", 1) instanceof IOException);
        failure(() -> client.getEntry("cancel", null, null), "transport", "cancelled", 2);
        check(failure(() -> client.getEntry("offline", null, null), "transport", "transport_failed", 2)
            instanceof ValioCallException network && network.getCause() == disconnected);
        check(failure(() -> client.getEntry("timeout", null, null), "transport", "timeout", 2)
            instanceof ValioCallException.Timeout timeout && timeout.getCause() instanceof SocketTimeoutException);
        check(failure(() -> client.getEntry("busy", null, REQUEST, call -> { }), "http", "http_error", 3)
            .getCause().getMessage().equals("getEntry: HTTP 429"));
        check(events.getLast().kind() == ValioCallDiagnostic.Code.HTTP_ERROR);
        check(REQUEST.equals(events.getFirst().requestId()) && RESPONSE.equals(events.getLast().responseId()));
        check(events.getLast().status() == 429 && events.getLast().retryAfterSeconds() == 30L);
        check(failure(() -> client.getEntry("syntax", null, null), "response-json", "invalid_json", 3)
            .getCause() instanceof com.fasterxml.jackson.core.JsonProcessingException);
        check(events.getLast().kind() == ValioCallDiagnostic.Code.INVALID_JSON);
        check(events.getLast().status() == 200 && events.getLast().requestId() == null);
        failure(() -> client.getEntry("shape", null, null), "response-validation", "response_validation_failed", 3);
        failure(() -> client.getEntry("missing", null, null), "response-validation", "response_validation_failed", 3);
        failure(() -> client.getEntry("interrupted", null, null), "response-receive", "response_receive_failed", 3);
        check(events.getLast().status() == 200);
        var invalidMapper = new ObjectMapper() {
            @Override public <T> T readValue(InputStream input, Class<T> target) throws IOException {
                throw InvalidDefinitionException.from((com.fasterxml.jackson.core.JsonParser) null,
                    "private configuration", constructType(target));
            }
        };
        var invalidClient = new EntriesApi(http, url, invalidMapper, events::add);
        failure(() -> invalidClient.getEntry("mapper", null, null), "response-processing", "response_processing_failed", 3);
        new EntriesApi(http, url, new ObjectMapper()).ping();
    }
}

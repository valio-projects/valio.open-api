import com.fasterxml.jackson.core.JsonProcessingException;
import com.fasterxml.jackson.core.exc.StreamReadException;
import com.fasterxml.jackson.databind.JsonMappingException;
import com.fasterxml.jackson.databind.exc.InvalidDefinitionException;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.time.Instant;
import java.time.LocalDateTime;
import java.time.ZoneOffset;
import java.time.format.DateTimeFormatter;
import java.time.format.DateTimeParseException;
import java.time.format.ResolverStyle;
import java.util.Locale;
import java.util.concurrent.CancellationException;
import java.util.function.Consumer;
import java.util.regex.Pattern;
import okhttp3.Call;
import okhttp3.Headers;
import okhttp3.Request;
import okhttp3.Response;

/** Immutable metadata for one generated OkHttp operation. Never contains a URL, body or exception. */
public record ValioCallDiagnostic(
    String operationId, String method, String path, String stage, String code,
    Integer status, String requestId, String responseId, String traceId, Long retryAfterSeconds
) implements java.io.Serializable {
    /** Stable event categories. The code() accessor retains its portable snake-case spelling. */
    public enum Code {
        REQUEST_VALIDATION_FAILED, REQUEST_SERIALIZATION_FAILED, REQUEST_SENT, TRANSPORT_FAILED, TIMEOUT,
        CANCELLED, RESPONSE_RECEIVED, RESPONSE_RECEIVE_FAILED, HTTP_ERROR, INVALID_JSON,
        RESPONSE_VALIDATION_FAILED, RESPONSE_PROCESSING_FAILED
    }

    /** Returns the typed counterpart of the platform-independent code. */
    public Code kind() { return Code.valueOf(code.toUpperCase(Locale.ROOT)); }

    private static final Pattern UUID = Pattern.compile(
        "(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}", Pattern.CASE_INSENSITIVE);
    private static final Pattern TRACE = Pattern.compile("(?!0{32})[a-f0-9]{32}", Pattern.CASE_INSENSITIVE);
    private static final Pattern PARENT = Pattern.compile(
        "(?!ff)[a-f0-9]{2}-((?!0{32})[a-f0-9]{32})-(?!0{16})[a-f0-9]{16}-[a-f0-9]{2}", Pattern.CASE_INSENSITIVE);
    private static final DateTimeFormatter HTTP_DATE = DateTimeFormatter
        .ofPattern("EEE, dd MMM uuuu HH:mm:ss 'GMT'", Locale.US).withResolverStyle(ResolverStyle.STRICT);

    private static String valid(String value, Pattern format) {
        return value != null && format.matcher(value).matches() ? value : null;
    }

    private static String single(Headers headers, String name) {
        var values = headers.values(name);
        return values.size() == 1 ? values.get(0) : null;
    }

    private static String trace(Headers headers) {
        String id = valid(single(headers, "X-Trace-ID"), TRACE);
        String parent = single(headers, "traceparent");
        if (id != null || parent == null) return id;
        var match = PARENT.matcher(parent);
        return match.matches() ? match.group(1) : null;
    }

    private static Long date(String value) {
        if (value == null || value.length() != 29) return null;
        try {
            return LocalDateTime.parse(value, HTTP_DATE).toEpochSecond(ZoneOffset.UTC);
        } catch (DateTimeParseException ignored) {
            return null;
        }
    }

    private static Long retryAfter(Headers headers) {
        String value = single(headers, "Retry-After");
        if (value == null) return null;
        if (value.matches("[0-9]+")) {
            try {
                long seconds = Long.parseLong(value);
                return seconds <= 9_007_199_254_740_991L ? seconds : null;
            } catch (NumberFormatException ignored) {
                return null;
            }
        }
        Long target = date(value);
        if (target == null) return null;
        Long source = date(single(headers, "Date"));
        return Math.max(0L, target - (source == null ? Instant.now().getEpochSecond() : source));
    }

    private enum Phase {
        REQUEST("request-validation", "request_validation_failed"),
        SERIALIZE("request-serialization", "request_serialization_failed"),
        TRANSPORT("transport", "transport_failed"),
        RECEIVE("response-receive", "response_receive_failed"),
        HTTP("http", "http_error"),
        JSON("response-json", "invalid_json"),
        VALIDATE("response-validation", "response_validation_failed"),
        PROCESS("response-processing", "response_processing_failed");

        final String stage;
        final String failure;

        Phase(String stage, String failure) {
            this.stage = stage;
            this.failure = failure;
        }
    }

    /** State is scoped to one synchronous Call, including any retries inside the injected OkHttp pipeline. */
    static final class Attempt {
        private final String operationId;
        private final String method;
        private final String path;
        private final Consumer<ValioCallDiagnostic> observer;
        private Phase phase = Phase.REQUEST;
        private boolean readingStream;
        private Call call;
        private Integer status;
        private String requestId;
        private String responseId;
        private String traceId;
        private Long retryAfterSeconds;

        Attempt(String operationId, String method, String path, Consumer<ValioCallDiagnostic> observer) {
            this.operationId = operationId;
            this.method = method;
            this.path = path;
            this.observer = observer;
        }

        void invalidRequest() { phase = Phase.REQUEST; }
        void serializing() { phase = Phase.SERIALIZE; }
        void track(Call call) { this.call = call; }
        void sent() { report(Phase.TRANSPORT, "request_sent"); }
        void processing() {
            phase = Phase.PROCESS;
            readingStream = true;
        }
        void invalidJson() { phase = Phase.JSON; }
        void invalidResponse() { phase = Phase.VALIDATE; }

        void transport(Request request) {
            phase = Phase.TRANSPORT;
            correlate(request.headers());
        }

        private void correlate(Headers headers) {
            String request = valid(single(headers, "X-Request-ID"), UUID);
            String trace = trace(headers);
            if (request != null) requestId = request;
            if (trace != null) traceId = trace;
        }

        void received(Response response) {
            phase = Phase.RECEIVE;
            status = response.code();
            // The final request may carry IDs assigned by an interceptor or authenticator.
            correlate(response.request().headers());
            if (response.networkResponse() != null) correlate(response.networkResponse().request().headers());
            correlate(response.headers());
            responseId = valid(single(response.headers(), "X-Response-ID"), UUID);
            retryAfterSeconds = retryAfter(response.headers());
            report(Phase.RECEIVE, "response_received");
            if (!response.isSuccessful()) phase = Phase.HTTP;
        }

        void decodingFailed(JsonProcessingException error) {
            readingStream = false;
            if (error instanceof InvalidDefinitionException) {
                phase = Phase.PROCESS;
                return;
            }
            phase = error instanceof JsonMappingException && !(error.getCause() instanceof StreamReadException)
                ? Phase.VALIDATE : Phase.JSON;
        }

        IOException failed(Exception error) {
            if (phase == Phase.TRANSPORT || phase == Phase.RECEIVE || phase == Phase.PROCESS) {
                if (error instanceof InterruptedIOException && !Thread.currentThread().isInterrupted()) {
                    return new ValioCallException.Timeout(report(Phase.TRANSPORT, "timeout"), error);
                }
                if (error instanceof CancellationException || error instanceof InterruptedIOException ||
                    (call != null && call.isCanceled())) {
                    report(Phase.TRANSPORT, "cancelled");
                    if (error instanceof RuntimeException runtime) throw runtime;
                    if (error instanceof IOException io) return io;
                    return new IOException("Canceled", error);
                }
                // Jackson reads the response stream lazily. IO failures can surface during readValue.
                if (readingStream && error instanceof IOException) phase = Phase.RECEIVE;
            }
            var failure = report(phase, phase.failure);
            if (phase == Phase.REQUEST) throw new ValioCallException.InvalidRequest(failure, error);
            return new ValioCallException(failure, error);
        }

        private ValioCallDiagnostic report(Phase event, String code) {
            var diagnostic = new ValioCallDiagnostic(operationId, method, path, event.stage, code,
                status, requestId, responseId, traceId, retryAfterSeconds);
            if (observer == null) return diagnostic;
            try {
                observer.accept(diagnostic);
            } catch (Exception | AssertionError ignored) {
                // Observer failures cannot change the call's result or replace the original exception.
            }
            return diagnostic;
        }
    }
}

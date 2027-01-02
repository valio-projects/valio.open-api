import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import okhttp3.Headers
import okhttp3.Request
import okhttp3.Response
import java.io.InterruptedIOException
import java.io.IOException
import java.net.SocketTimeoutException
import java.text.SimpleDateFormat
import java.util.Locale
import java.util.TimeZone

/** Safe metadata from one generated call. [path] is the OpenAPI template. */
data class ValioCallDiagnostic(
    val operationId: String,
    val method: String,
    val path: String,
    val stage: String,
    val code: String,
    val status: Int? = null,
    val requestId: String? = null,
    val responseId: String? = null,
    val traceId: String? = null,
    val retryAfterSeconds: Long? = null,
) {
    /** Typed counterpart of the portable snake-case event code. */
    val kind: ValioCallCode get() = ValioCallCode.valueOf(code.uppercase(Locale.ROOT))
}

enum class ValioCallCode {
    REQUEST_VALIDATION_FAILED, REQUEST_SERIALIZATION_FAILED, REQUEST_SENT, TRANSPORT_FAILED, TIMEOUT,
    CANCELLED, RESPONSE_RECEIVED, RESPONSE_RECEIVE_FAILED, HTTP_ERROR, INVALID_JSON,
    RESPONSE_VALIDATION_FAILED, RESPONSE_PROCESSING_FAILED
}

/** The native cause may contain private data. Only [diagnostic] is intended for telemetry. */
class ValioCallException internal constructor(val diagnostic: ValioCallDiagnostic, cause: Exception) :
    IOException(diagnostic.operationId + " failed: " + diagnostic.code, cause) {

    class InvalidRequest internal constructor(val diagnostic: ValioCallDiagnostic, cause: Exception) :
        IllegalArgumentException(diagnostic.operationId + " failed: " + diagnostic.code, cause)

    class Timeout internal constructor(val diagnostic: ValioCallDiagnostic, cause: Exception) :
        SocketTimeoutException(diagnostic.operationId + " failed: " + diagnostic.code) {
        init { initCause(cause) }
    }
}

internal enum class ValioDiagnosticPhase(val stage: String, val code: String) {
    REQUEST_VALIDATION("request-validation", "request_validation_failed"),
    REQUEST_SERIALIZATION("request-serialization", "request_serialization_failed"),
    TRANSPORT("transport", "transport_failed"),
    TIMEOUT("transport", "timeout"),
    CANCELLED("transport", "cancelled"),
    RESPONSE_RECEIVE("response-receive", "response_receive_failed"),
    HTTP("http", "http_error"),
    RESPONSE_JSON("response-json", "invalid_json"),
    RESPONSE_VALIDATION("response-validation", "response_validation_failed"),
    RESPONSE_PROCESSING("response-processing", "response_processing_failed"),
}

internal suspend fun <T> observeValioCall(
    operationId: String,
    method: String,
    path: String,
    observer: ((ValioCallDiagnostic) -> Unit)?,
    block: suspend (ValioCallObservation?) -> T,
): T {
    val call = ValioCallObservation(operationId, method, path, observer)
    try {
        return block(call)
    } catch (failure: Exception) {
        val diagnostic = call.failed(failure)
        if (failure is CancellationException || diagnostic.kind == ValioCallCode.CANCELLED) throw failure
        throw when (diagnostic.kind) {
            ValioCallCode.TIMEOUT -> ValioCallException.Timeout(diagnostic, failure)
            ValioCallCode.REQUEST_VALIDATION_FAILED -> ValioCallException.InvalidRequest(diagnostic, failure)
            else -> ValioCallException(diagnostic, failure)
        }
    }
}

internal class ValioCallObservation(
    operationId: String,
    method: String,
    path: String,
    private val observer: ((ValioCallDiagnostic) -> Unit)?,
) {
    // OkHttp's callback publishes the received metadata before buffering the body.
    @Volatile private var current = ValioCallDiagnostic(operationId, method, path,
        ValioDiagnosticPhase.REQUEST_VALIDATION.stage, ValioDiagnosticPhase.REQUEST_VALIDATION.code)
    private var responseReported = false

    fun enter(phase: ValioDiagnosticPhase) {
        current = current.copy(stage = phase.stage, code = phase.code)
    }

    fun sending(request: Request) {
        current = current.copy(
            stage = ValioDiagnosticPhase.TRANSPORT.stage,
            code = ValioDiagnosticPhase.TRANSPORT.code,
            requestId = request.headers.safeId("x-request-id"),
            traceId = request.headers.safeTraceId(),
        )
        report(current.copy(code = "request_sent"))
    }

    fun receiving(response: Response) {
        val headers = response.headers
        val sent = response.networkResponse?.request?.headers ?: response.request.headers
        current = current.copy(
            stage = ValioDiagnosticPhase.RESPONSE_RECEIVE.stage,
            code = ValioDiagnosticPhase.RESPONSE_RECEIVE.code,
            status = response.code,
            requestId = headers.safeId("x-request-id") ?: sent.safeId("x-request-id") ?: current.requestId,
            responseId = headers.safeId("x-response-id"),
            traceId = headers.safeTraceId() ?: sent.safeTraceId() ?: current.traceId,
            retryAfterSeconds = headers.retryAfterSeconds(),
        )
    }

    fun received() {
        received(current)
        enter(ValioDiagnosticPhase.RESPONSE_PROCESSING)
    }

    fun nativeFailure(failure: Exception, cancelled: Boolean) {
        when {
            failure is SocketTimeoutException ||
                (failure is InterruptedIOException && failure.message == "timeout") -> enter(ValioDiagnosticPhase.TIMEOUT)
            cancelled -> enter(ValioDiagnosticPhase.CANCELLED)
        }
    }

    // kotlinx.serialization reports syntax and typed decode failures through the same public exception hierarchy.
    fun decodingFailed(json: Json, raw: String) {
        val parsed = runCatching { json.parseToJsonElement(raw).validSyntax(json) }.getOrDefault(false)
        enter(if (parsed) ValioDiagnosticPhase.RESPONSE_VALIDATION else ValioDiagnosticPhase.RESPONSE_JSON)
    }

    fun failed(failure: Exception): ValioCallDiagnostic {
        val snapshot = current
        received(snapshot)
        val phase = when (failure) {
            is TimeoutCancellationException -> ValioDiagnosticPhase.TIMEOUT
            is CancellationException -> ValioDiagnosticPhase.CANCELLED
            else -> null
        }
        val diagnostic = if (phase == null) snapshot else snapshot.copy(stage = phase.stage, code = phase.code)
        report(diagnostic)
        return diagnostic
    }

    private fun received(snapshot: ValioCallDiagnostic) {
        if (snapshot.status == null || responseReported) return
        responseReported = true
        report(snapshot.copy(stage = ValioDiagnosticPhase.RESPONSE_RECEIVE.stage, code = "response_received"))
    }

    private fun report(event: ValioCallDiagnostic) {
        try {
            observer?.invoke(event)
        } catch (ignored: Throwable) {
            // Observation must preserve the application's result and native exception.
        }
    }
}

private val identifier = Regex("(?!0{8}(?:-0{4}){3}-0{12}$)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", RegexOption.IGNORE_CASE)
private val traceIdentifier = Regex("(?!0{32}$)[0-9a-f]{32}", RegexOption.IGNORE_CASE)
private val traceParent = Regex("(?!ff)[0-9a-f]{2}-([0-9a-f]{32})-(?!0{16})[0-9a-f]{16}-[0-9a-f]{2}", RegexOption.IGNORE_CASE)
private val delay = Regex("[0-9]+")
private val jsonNumber = Regex("-?(?:0|[1-9][0-9]*)(?:\\.[0-9]+)?(?:[eE][+-]?[0-9]+)?")

private fun Headers.singleValue(name: String): String? = values(name).singleOrNull()

private fun Headers.safeId(name: String): String? = singleValue(name)?.takeIf(identifier::matches)

private fun Headers.safeTraceId(): String? =
    singleValue("x-trace-id")?.takeIf(traceIdentifier::matches)
        ?: singleValue("traceparent")?.let(traceParent::matchEntire)?.groupValues?.get(1)?.takeIf(traceIdentifier::matches)

private fun Headers.retryAfterSeconds(): Long? {
    val value = singleValue("retry-after") ?: return null
    if (delay.matches(value)) return value.toLongOrNull()?.takeIf { it <= 9_007_199_254_740_991L }
    val target = httpDate(value) ?: return null
    val source = httpDate(singleValue("date")) ?: System.currentTimeMillis()
    return ((target - source + 999L) / 1000L).coerceAtLeast(0L)
}

private fun httpDate(value: String?): Long? {
    if (value?.length != 29) return null
    val format = SimpleDateFormat("EEE, dd MMM yyyy HH:mm:ss 'GMT'", Locale.US).apply {
        timeZone = TimeZone.getTimeZone("GMT")
        isLenient = false
    }
    return runCatching { format.parse(value)?.takeIf { format.format(it) == value }?.time }.getOrNull()
}

private fun JsonElement.validSyntax(json: Json): Boolean = when (this) {
    JsonNull -> true
    is JsonObject -> values.all { it.validSyntax(json) }
    is JsonArray -> all { it.validSyntax(json) }
    is JsonPrimitive -> isString || json.configuration.isLenient || content in setOf("true", "false") ||
        jsonNumber.matches(content) || (json.configuration.allowSpecialFloatingPointValues &&
        content in setOf("NaN", "Infinity", "-Infinity"))
}

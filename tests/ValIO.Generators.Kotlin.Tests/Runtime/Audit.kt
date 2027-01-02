import audit.enabled.api.EntriesApi
import audit.enabled.api.ValioCallDiagnostic
import audit.enabled.api.ValioCallCode
import audit.enabled.api.ValioCallException
import audit.enabled.models.Entry
import com.sun.net.httpserver.HttpServer
import kotlinx.coroutines.*
import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNamingStrategy
import okhttp3.*
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.ResponseBody.Companion.toResponseBody
import okio.*
import java.io.IOException
import java.net.SocketTimeoutException
import java.net.InetSocketAddress
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicBoolean

private const val requestId = "07d3bcd9-adb8-4918-a67a-5e32ea4dd51c"
private const val responseId = "33e82321-6de2-40f3-a9ab-e1806abccf14"
private const val traceId = "1234567890abcdef1234567890abcdef"
private val events = CopyOnWriteArrayList<ValioCallDiagnostic>()
private val disconnected = IOException("private disconnect")
private val broken = IOException("private truncated body")
private val started = AtomicBoolean()
private val cancelled = AtomicBoolean()
private val mediaType = "application/json".toMediaType()

private fun brokenBody() = object: ResponseBody() {
    val stream = object: Source {
        override fun read(sink: Buffer, byteCount: Long): Long = throw broken
        override fun close() {}
        override fun timeout(): Timeout = Timeout.NONE
    }.buffer()
    override fun contentType(): MediaType = mediaType
    override fun contentLength(): Long = -1
    override fun source(): BufferedSource = stream
}

private val http = OkHttpClient.Builder().addInterceptor { chain ->
    val original = chain.request()
    val request = original.newBuilder()
        .header("Authorization", "Bearer private token")
        .header("x-request-id", requestId)
        .build()
    val mode = if (request.url.encodedPath.startsWith("/labels/")) {
        check(request.url.encodedPath == request.url.toUri().rawPath)
        "labels"
    } else if (request.url.encodedPath.startsWith("/segments/")) {
        val empty = request.url.pathSegments[1] == "accepted"
        val part = "a%2Fb%3F%23%25,x%20y%2C%2B~"
        val id = if (empty) "accepted" else "a%2Fb%3F%23%25"
        check(request.url.encodedPath == "/segments/$id/$part/$part-z%2F%23%25")
        check(request.url.query == null && request.url.fragment == null)
        if (empty) "accepted" else "segments"
    } else request.url.pathSegments.last()
    val status = when (mode) {
        "plain", "quoted", "body-probe" -> {
            check(original.body == null && original.method == (if (mode == "body-probe") "HEAD" else "GET"))
            200
        }
        "a/b" -> {
            check(original.url.encodedPath.equals("/wire/a%2Fb", ignoreCase = true))
            check(original.url.queryParameterValues("tag.value") == listOf("private & first", "private+second"))
            check(original.url.queryParameter("mode") == "one|two")
            check(original.header("X-Request-ID") == requestId)
            200
        }
        "nothing", "reset" -> {
            check(original.url.query == null && original.header("X-Request-ID") == null)
            if (mode == "reset") 205 else 204
        }
        "optional", "nullable" -> {
            val buffer = Buffer()
            original.body!!.writeTo(buffer)
            check(buffer.readUtf8() == (if (mode == "optional") "" else "null"))
            204
        }
        "head" -> {
            check(original.method == "HEAD")
            200
        }
        "offline" -> throw disconnected
        "timeout" -> throw SocketTimeoutException("private timeout")
        "cancel", "deadline" -> {
            started.set(true)
            for (step in 1..1000) {
                if (chain.call().isCanceled()) break
                Thread.sleep(5)
            }
            cancelled.set(chain.call().isCanceled())
            throw IOException("private cancellation")
        }
        "accepted" -> 202
        "busy" -> 429
        "unavailable" -> 503
        "submit" -> {
            val buffer = Buffer()
            request.body!!.writeTo(buffer)
            check("private name" in buffer.readUtf8())
            204
        }
        else -> 200
    }
    val payload = when (mode) {
        "labels" -> request.url.toUri().rawPath
        "integer" -> "42"
        "plain" -> "two words"
        "quoted" -> "\"two words\""
        "body-probe" -> ""
        "syntax" -> "{\"id\":7,"
        "garbage" -> "private invalid token"
        "empty", "submit", "optional", "nullable", "nothing", "reset", "head", "accepted" -> ""
        "shape" -> "{\"id\":7}"
        "busy", "unavailable" -> "private server info"
        else -> "{\"id\":7,\"name\":\"private name\",\"score\":2.5}"
    }
    val contentType = if (mode == "plain" || mode == "labels") "text/plain".toMediaType() else mediaType
    Response.Builder().request(request).protocol(Protocol.HTTP_1_1)
        .header("Content-Type", contentType.toString())
        .code(status).message("private server message")
        .header("Date", "Sun, 06 Nov 1994 08:49:37 GMT")
        .header("Retry-After", when (mode) {
            "busy" -> "17"
            "unavailable" -> "Sun, 06 Nov 1994 08:50:07 GMT"
            else -> "private delay"
        })
        .header("X-Response-ID", if (mode == "busy") responseId else "private identifier")
        .header("X-Trace-ID", "00000000000000000000000000000000")
        .header("traceparent", "00-" + traceId + "-0123456789abcdef-01")
        .body(if (mode == "broken" || mode == "accepted") brokenBody() else payload.toResponseBody(contentType)).build()
}.build()

private val baseUrl = "https://private.invalid/".toHttpUrl()
private val client = EntriesApi(http, baseUrl, Json) { event ->
    events.add(event)
    error("private observer error")
}

private fun verify(case: String, vararg codes: String) {
    check(events.map { it.code } == codes.toList()) { "$case -> $events" }
    check("private" !in events.toString()) { "$case leaks metadata" }
    check(events.all {
        if (case == "submit" || case == "serialization")
            it.operationId == "submit" && it.method == "POST" && it.path == "/submit"
        else if (case == "validation")
            it.operationId == "validate" && it.method == "GET" && it.path == "/validation"
        else
            it.operationId == "getEntry" && it.method == "GET" && it.path == "/entries/{id}"
    }) { "$case: wrong contract -> $events" }
    println("PASS $case " + events.joinToString { it.stage + "/" + it.code + "@" + it.status })
}

private suspend fun failure(mode: String, code: String, status: Int? = null): Throwable {
    events.clear()
    val error = runCatching { client.getEntry(mode, "private query") }.exceptionOrNull() ?: error(mode)
    if (status == null) verify(mode, "request_sent", code)
    else verify(mode, "request_sent", "response_received", code)
    check(events.last().status == status)
    val diagnostic = when (error) {
        is ValioCallException -> error.diagnostic
        is ValioCallException.Timeout -> error.diagnostic
        else -> throw error
    }
    check(error.cause != null && diagnostic === events.last())
    check("private" !in error.toString())
    return error
}

private suspend fun loopback() {
    val server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
    server.createContext("/entries/") { exchange ->
        exchange.use {
            val status = exchange.requestURI.path.substringAfterLast('/').toInt()
            val raw = when (status) {
                200 -> "{\"id\":18,\"name\":\"private wire body\",\"score\":2.5}"
                else -> "private wire rejection"
            }.toByteArray()
            exchange.responseHeaders.add("Content-Type", "application/json")
            exchange.responseHeaders.add("X-Response-ID", responseId)
            exchange.responseHeaders.add("Retry-After", "90")
            exchange.sendResponseHeaders(status, raw.size.toLong())
            exchange.responseBody.use { out -> out.write(raw) }
        }
    }
    server.start()
    val transport = OkHttpClient.Builder().proxy(java.net.Proxy.NO_PROXY).addNetworkInterceptor { chain ->
        chain.proceed(chain.request().newBuilder()
            .header("X-Request-ID", requestId)
            .header("Authorization", "Bearer private network token")
            .build())
    }.build()
    try {
        val url = "http://127.0.0.1:" + server.address.port + "/"
        val api = EntriesApi(transport, url.toHttpUrl(), Json, events::add)
        for (status in listOf(200, 429, 503)) {
            events.clear()
            val result = runCatching { api.getEntry(status.toString(), "private wire query") }
            if (status == 200) {
                check(result.getOrThrow().id == 18)
                verify("loopback $status", "request_sent", "response_received")
            } else {
                check(result.exceptionOrNull()?.cause?.message == "getEntry: HTTP $status")
                verify("loopback $status", "request_sent", "response_received", "http_error")
            }
            check(events.last().requestId == requestId && events.last().responseId == responseId)
            check(events.last().retryAfterSeconds == 90L && events.last().status == status)
        }
    } finally {
        server.stop(0)
        transport.dispatcher.executorService.shutdownNow()
        transport.connectionPool.evictAll()
    }
}

@OptIn(ExperimentalSerializationApi::class)
fun main() = runBlocking {
    try {
        val baseline = audit.disabled.api.EntriesApi(http, baseUrl, Json)
        check(baseline.getEntry("before", null).id == 7)
        check(EntriesApi(http, baseUrl, Json).getEntry("unobserved", null).id == 7)
        check(events.isEmpty())
        println("PASS baseline and omitted observer")
        val keys = listOf("a/b?#%", "x y,+~")
        check(client.segments("a/b?#%", keys, "z/#%")?.id == 7)
        check(client.segments("accepted", keys, "z/#%") == null && events.last().status == 202)
        check(events.size == 4 && events.all { it.path == "/segments/{id}/{keys}/{keys}-{suffix}" })
        check(client.compound("noth", "ing") == null && events.last().status == 204)
        events.clear()
        check(runCatching { client.compound(".", ".") }.exceptionOrNull() is ValioCallException.InvalidRequest)
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        events.clear()
        check(runCatching { client.segments("abc", listOf(".."), "tail") }.exceptionOrNull() is ValioCallException.InvalidRequest)
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        events.clear()
        println("PASS escaped simple arrays, repeated substitutions, compound paths and wildcard statuses")
        val prices = listOf(1.25, -0.5)
        check(client.labels(listOf("a.b", "c"), prices) == "/labels/.a%2Eb.c/.1%2E25.-0%2E5")
        check(client.labels(listOf("a", "b", "c"), prices) == "/labels/.a.b.c/.1%2E25.-0%2E5")
        check(baseline.labels(listOf("a%2Eb", "c"), prices) == "/labels/.a%252Eb.c/.1%2E25.-0%2E5")
        events.clear()
        check(runCatching { client.labels(listOf("."), prices) }.exceptionOrNull() is ValioCallException.InvalidRequest)
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        check(client.readMedia("plain") == "two words")
        check(client.readMedia("quoted") == "two words")
        check(client.readInteger() == 42)
        client.bodyProbe()
        events.clear()
        val rejectedGet = runCatching { client.readMedia("plain", "private body") }.exceptionOrNull()
        check(rejectedGet is ValioCallException.InvalidRequest && rejectedGet.cause!!.message!!.contains("readMedia"))
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        events.clear()
        val rejectedHead = runCatching { client.bodyProbe("private body") }.exceptionOrNull()
        check(rejectedHead is ValioCallException.InvalidRequest && rejectedHead.cause!!.message!!.contains("bodyProbe"))
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        events.clear()
        println("PASS OkHttp raw labels /labels/.a%2Eb.c/.1%2E25.-0%2E5, text/JSON selection and GET/HEAD body guards")
        check(client.wire("a/b", listOf("private & first", "private+second"), listOf("one", "two"), requestId)?.id == 7)
        check(events.size == 2 && events.first().requestId == requestId && events.last().status == 200)
        check(events.all { it.path == "/wire/{entry-id}" && it.operationId == "wire" })
        check("private" !in events.toString())
        for ((mode, status) in listOf("nothing" to 204, "reset" to 205)) {
            events.clear()
            check(client.wire(mode) == null)
            check(events.size == 2 && events.last().status == status)
        }
        events.clear()
        client.probe()
        check(events.size == 2 && events.last().method == "HEAD")
        events.clear()
        client.optional()
        client.nullable(null)
        check(events.size == 4 && events.last().status == 204)
        events.clear()
        val invalidHeader = runCatching { client.wire("a/b", null, null, "private\nheader") }.exceptionOrNull()
        check(invalidHeader is ValioCallException.InvalidRequest && invalidHeader.cause is IllegalArgumentException)
        check(invalidHeader.diagnostic === events.single() && "private" !in invalidHeader.toString())
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        events.clear()
        check(runCatching { client.wire("..") }.exceptionOrNull() is ValioCallException.InvalidRequest)
        check(events.single().kind == ValioCallCode.REQUEST_VALIDATION_FAILED)
        events.clear()
        println("PASS wire names, encoded path, optional and nullable bodies, HEAD, 204, 205 and invalid inputs")
        val entry = client.getEntry("private-path", "private query")
        check(entry == Entry(7, "private name", 2.5))
        verify("success", "request_sent", "response_received")
        val received = events.last()
        check(received.status == 200 && received.traceId == traceId && received.requestId == requestId)
        check(received.responseId == null && received.retryAfterSeconds == null)
        events.clear()
        client.submit(entry)
        verify("submit", "request_sent", "response_received")
        check(events.last().status == 204)
        events.clear()
        val serialization = runCatching { client.submit(entry.copy(score = Double.NaN)) }.exceptionOrNull()
        check(serialization is ValioCallException && serialization.cause is SerializationException)
        check(serialization.diagnostic === events.single() && serialization.diagnostic.kind == ValioCallCode.REQUEST_SERIALIZATION_FAILED)
        verify("serialization", "request_serialization_failed")
        events.clear()
        check(runCatching { client.validate(entry) }.exceptionOrNull() is ValioCallException.InvalidRequest)
        verify("validation", "request_validation_failed")
        events.clear()
        val processorFailure = IllegalStateException("private configuration")
        val custom = Json { namingStrategy = JsonNamingStrategy { _, _, _ -> throw processorFailure } }
        val invalidReader = EntriesApi(http, baseUrl, custom, events::add)
        check(runCatching { invalidReader.getEntry("processing", null) }.exceptionOrNull()?.cause === processorFailure)
        verify("processing", "request_sent", "response_received", "response_processing_failed")
        check(failure("offline", "transport_failed").cause === disconnected)
        val timeout = failure("timeout", "timeout")
        check(timeout is ValioCallException.Timeout && timeout.cause is SocketTimeoutException)
        check(failure("busy", "http_error", 429).cause?.message == "getEntry: HTTP 429")
        check(events.last().retryAfterSeconds == 17L && events.last().responseId == responseId)
        failure("unavailable", "http_error", 503)
        check(events.last().retryAfterSeconds == 30L)
        check(failure("broken", "response_receive_failed", 200).cause === broken)
        check(failure("syntax", "invalid_json", 200).cause is SerializationException)
        check(failure("garbage", "invalid_json", 200).cause is SerializationException)
        check(failure("empty", "invalid_json", 200).cause is IllegalStateException)
        check(failure("shape", "response_validation_failed", 200).cause is SerializationException)
        events.clear()
        val running = launch { client.getEntry("cancel", null) }
        withTimeout(3000L) { while (!started.get()) delay(5) }
        running.cancelAndJoin()
        withTimeout(3000L) { while (!cancelled.get()) delay(5) }
        verify("native cancellation", "request_sent", "cancelled")
        events.clear()
        started.set(false)
        cancelled.set(false)
        check(withTimeoutOrNull(400L) { client.getEntry("deadline", null) } == null)
        withTimeout(3000L) { while (!cancelled.get()) delay(5) }
        verify("coroutine timeout", "request_sent", "timeout")
        loopback()
    } finally {
        http.dispatcher.executorService.shutdownNow()
        http.connectionPool.evictAll()
    }
}

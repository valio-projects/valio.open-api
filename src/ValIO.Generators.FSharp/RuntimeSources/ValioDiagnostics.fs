open System
open System.Globalization
open System.Net.Http
open System.Net.Http.Headers
open System.Runtime.ExceptionServices
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open RestSharp
open RestSharp.Interceptors

/// Immutable per-call metadata suitable for telemetry.
type ValioCallDiagnostic = {
    /// The operation identifier in the source API contract.
    OperationId: string
    /// The uppercase HTTP verb.
    Method: string
    /// The OpenAPI path template with any query or fragment removed.
    Path: string
    /// The observed HTTP status in the range 100 through 599, if available.
    Status: int option
    /// A single nonempty UUID from the request or response correlation header.
    RequestId: string option
    /// A single nonempty UUID supplied by the response.
    ResponseId: string option
    /// A nonzero hexadecimal trace identifier from X-Trace-Id or traceparent.
    TraceId: string option
    /// The bounded Retry-After interval in whole seconds. The client does not retry automatically.
    RetryAfterSeconds: int64 option
    /// The observed request or response boundary.
    Stage: string
    /// A stable milestone or error category without the original exception text.
    Code: string
}

/// Options scoped to a single operation invocation.
type ValioCallOptions =
    { /// Observes metadata without participating in request or response processing.
      OnValioDiagnostic: (ValioCallDiagnostic -> unit) option }

    /// Uses the same error model without a callback.
    static member Default = { OnValioDiagnostic = None }

/// The generated operation failed. Use Diagnostic for logging. The inner cause may contain private data.
[<Sealed>]
type ValioCallException internal (diagnostic: ValioCallDiagnostic, cause: exn) =
    inherit Exception(diagnostic.OperationId + " failed: " + diagnostic.Code, cause)

    /// The safe metadata supplied to the per-call observer.
    member _.Diagnostic = diagnostic

    /// Formats the wrapper without traversing potentially sensitive inner exception messages.
    override this.ToString() =
        let stack = if isNull this.StackTrace then "" else Environment.NewLine + this.StackTrace
        this.GetType().FullName + ": " + this.Message + stack

let private diagnosticKey = "ValIO.CallDiagnostic"

/// Reads structured metadata from a generated exception or an unwrapped native cancellation.
let tryGetCallDiagnostic (cause: exn) =
    match cause with
    | :? ValioCallException as error -> Some error.Diagnostic
    | :? OperationCanceledException ->
        try
            match cause.Data[diagnosticKey] with
            | :? ValioCallDiagnostic as diagnostic -> Some diagnostic
            | _ -> None
        with _ -> None
    | _ -> None

type private Failure =
    | RequestValidation
    | RequestSerialization
    | TransportFailed
    | Cancelled
    | Timeout
    | ResponseReceive
    | Http
    | InvalidJson
    | ResponseValidation
    | ResponseProcessing

let private describe = function
    | RequestValidation -> "request-validation", "request_validation_failed"
    | RequestSerialization -> "request-serialization", "request_serialization_failed"
    | TransportFailed -> "transport", "transport_failed"
    | Cancelled -> "transport", "cancelled"
    | Timeout -> "transport", "timeout"
    | ResponseReceive -> "response-receive", "response_receive_failed"
    | Http -> "http", "http_error"
    | InvalidJson -> "response-json", "invalid_json"
    | ResponseValidation -> "response-validation", "response_validation_failed"
    | ResponseProcessing -> "response-processing", "response_processing_failed"

let private singleValue (values: seq<string>) =
    use enumerator = values.GetEnumerator()
    if enumerator.MoveNext() then
        let value = enumerator.Current
        if enumerator.MoveNext() then None else Option.ofObj value
    else None

let private fromHttpHeaders (headers: HttpHeaders) name =
    try
        match headers.TryGetValues(name) with
        | true, values -> singleValue values
        | _ -> None
    with _ -> None

let private fromRestHeaders (headers: seq<HeaderParameter>) name =
    try
        if isNull headers then None else
            headers
            |> Seq.filter (fun header -> String.Equals(header.Name, name, StringComparison.OrdinalIgnoreCase))
            |> Seq.map (fun header -> header.Value)
            |> singleValue
    with _ -> None

let private uid (value: string) =
    match Guid.TryParseExact(value, "D") with
    | true, parsed when value.Length = 36 && parsed <> Guid.Empty -> Some value
    | _ -> None

let private tracePattern = Regex(@"\A[0-9a-fA-F]{32}\z")
let private traceParentPattern = Regex(@"\A(?![Ff]{2})[0-9a-fA-F]{2}-([0-9a-fA-F]{32})-(?!0{16})[0-9a-fA-F]{16}-[0-9a-fA-F]{2}\z")

let private traceId (value: string) =
    if value.Length = 32 && tracePattern.IsMatch(value) && value <> String('0', 32) then Some value else None

let private traceFromHeaders read =
    read "x-trace-id" |> Option.bind traceId |> Option.orElseWith (fun () ->
        read "traceparent" |> Option.bind (fun value ->
            if value.Length <> 55 then None else
                let matched = traceParentPattern.Match(value)
                if matched.Success then traceId matched.Groups[1].Value else None))

let private httpDate (value: string) =
    match DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) with
    | true, date when date.ToString("r", CultureInfo.InvariantCulture) = value -> Some date
    | _ -> None

let private retryDelay read =
    read "retry-after" |> Option.bind (fun (value: string) ->
        match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, seconds when seconds <= 9007199254740991L -> Some seconds
        | _ -> httpDate value |> Option.map (fun date ->
            let origin = read "date" |> Option.bind httpDate |> Option.defaultWith (fun () -> DateTimeOffset.UtcNow)
            int64 (max 0.0 (Math.Ceiling((date - origin).TotalSeconds)))))

let private isReceiveFailure (cause: exn) =
#if NET8_0_OR_GREATER
    let receiveError = function
        | HttpRequestError.InvalidResponse | HttpRequestError.ResponseEnded | HttpRequestError.ConfigurationLimitExceeded -> true
        | _ -> false
    match cause with
    | :? HttpRequestException as error -> receiveError error.HttpRequestError
    | :? HttpIOException as error -> receiveError error.HttpRequestError
    | _ -> false
#else
    false
#endif

let private isTimeout (cause: exn) =
    match cause with
    | :? TimeoutException -> true
    | :? OperationCanceledException when (cause.InnerException :? TimeoutException) -> true
    | _ -> false

let private decodeFailure (cause: exn) (content: string) =
    let parserError = cause :? JsonException || cause.InnerException :? JsonException
    if not parserError then ResponseProcessing
    elif String.IsNullOrWhiteSpace(content) then ResponseValidation
    else
        // Only disambiguate a native JSON parser error. The caller's codec still owns the result.
        try
            use _syntax = JsonDocument.Parse(content, JsonDocumentOptions(MaxDepth = Int32.MaxValue))
            ResponseValidation
        with
        | :? JsonException -> InvalidJson
        | _ -> ResponseProcessing

/// Tracks only the attempt visible at the RestSharp pipeline boundary.
type internal RestSharpCall(operationId: string, httpMethod: string, path: string, options: ValioCallOptions, cancellationToken: CancellationToken) =
    let template = path.Split([| '?'; '#' |], 2)[0]
    let mutable activeFailure = RequestValidation
    let mutable status = None
    let mutable requestId = None
    let mutable responseId = None
    let mutable trace = None
    let mutable retryAfterSeconds = None
    let mutable decoding = None

    let publish stage code =
        let diagnostic = {
            OperationId = operationId
            Method = httpMethod
            Path = template
            Status = status
            RequestId = requestId
            ResponseId = responseId
            TraceId = trace
            RetryAfterSeconds = retryAfterSeconds
            Stage = stage
            Code = code
        }
        try options.OnValioDiagnostic |> Option.iter (fun observe -> observe diagnostic) with _ -> ()
        diagnostic

    let readRequest read =
        requestId <- read "x-request-id" |> Option.bind uid |> Option.orElse requestId
        trace <- traceFromHeaders read |> Option.orElse trace

    let receive httpStatus read =
        if httpStatus >= 100 && httpStatus <= 599 then
            let firstResponse = Option.isNone status
            status <- Some httpStatus
            requestId <- read "x-request-id" |> Option.bind uid |> Option.orElse requestId
            responseId <- read "x-response-id" |> Option.bind uid |> Option.orElse responseId
            trace <- traceFromHeaders read |> Option.orElse trace
            retryAfterSeconds <- retryDelay read
            if firstResponse then publish "response-receive" "response_received" |> ignore

    let classifyResponse (response: RestResponse) =
        match response.ResponseStatus, int response.StatusCode with
        | ResponseStatus.TimedOut, _ -> Timeout
        | ResponseStatus.Aborted, _ -> Cancelled
        | _, 0 when isReceiveFailure response.ErrorException -> ResponseReceive
        | _, 0 -> TransportFailed
        | _, code when code < 100 || code > 599 -> ResponseReceive
        | _ when not response.IsSuccessStatusCode -> Http
        | _ -> ResponseProcessing

    let readExceptionStatus (cause: exn) =
        match status, cause with
        | None, (:? HttpRequestException as error) when error.StatusCode.HasValue ->
            let code = int error.StatusCode.Value
            if code >= 100 && code <= 599 then status <- Some code
        | _ -> ()

    let afterRequest (response: RestResponse) =
        receive (int response.StatusCode) (fromRestHeaders response.Headers)
        readExceptionStatus response.ErrorException
        activeFailure <- classifyResponse response

    let classifyThrown (cause: exn) =
        match cause, activeFailure, decoding with
        | (:? OperationCanceledException), _, _ when cancellationToken.IsCancellationRequested -> Cancelled
        | (:? OperationCanceledException), Timeout, _ -> Timeout
        | (:? OperationCanceledException), _, _ when isTimeout cause -> Timeout
        | (:? OperationCanceledException), _, _ -> Cancelled
        | _, (TransportFailed | ResponseReceive), _ when isTimeout cause -> Timeout
        | _, TransportFailed, _ when isReceiveFailure cause -> ResponseReceive
        | _, ResponseProcessing, Some (response: RestResponse) -> decodeFailure cause response.Content
        | _ -> activeFailure

    /// Marks the start of URI, header and body construction.
    member _.Serializing() = activeFailure <- RequestSerialization

    /// Installs observers on this request without modifying the caller's RestClient.
    member _.Attach(request: RestRequest) =
        let interceptor =
            { new Interceptor() with
                override _.BeforeHttpRequest(message, _) =
                    activeFailure <- TransportFailed
                    status <- None
                    requestId <- None
                    responseId <- None
                    trace <- None
                    retryAfterSeconds <- None
                    decoding <- None
                    readRequest (fromHttpHeaders message.Headers)
                    publish "transport" "request_sent" |> ignore
                    ValueTask()

                override _.AfterHttpRequest(message, _) =
                    activeFailure <- ResponseReceive
                    if not (isNull message.RequestMessage) then
                        readRequest (fromHttpHeaders message.RequestMessage.Headers)
                    receive (int message.StatusCode) (fromHttpHeaders message.Headers)
                    ValueTask()

                override _.AfterRequest(response, _) =
                    afterRequest response
                    ValueTask()

                override _.BeforeDeserialization(response, _) =
                    decoding <- Some response
                    ValueTask() }

        if isNull request.Interceptors then
            request.Interceptors <- ResizeArray()
        request.Interceptors.Add(interceptor)

    /// Classifies the transport or decoder result while publishing a received status only once.
    member _.Completed(response: RestResponse) =
        afterRequest response
        if activeFailure = ResponseProcessing && Option.isSome decoding && not (isNull response.ErrorException) then
            activeFailure <- decodeFailure response.ErrorException response.Content
        decoding <- None

    /// Preserves the observed HTTP status on a late timeout, leaving it absent before a response.
    member _.StatusCode = status |> Option.map enum<System.Net.HttpStatusCode> |> Option.toNullable

    /// Marks the validation of a payload expected for the selected response status.
    member _.ValidatingResponse() = activeFailure <- ResponseValidation

    /// Preserves the task result or native cancellation and attaches safe metadata to failures.
    member _.Run(work: Task<'T>) : Task<'T> = task {
        try
            return! work
        with cause ->
            readExceptionStatus cause
            let stage, code = describe (classifyThrown cause)
            let diagnostic = publish stage code
            match cause with
            | :? OperationCanceledException ->
                try cause.Data[diagnosticKey] <- diagnostic with _ -> ()
                ExceptionDispatchInfo.Capture(cause).Throw()
                return Unchecked.defaultof<'T>
            | _ ->
                return raise (ValioCallException(diagnostic, cause))
    }

//! Per-call diagnostic metadata for generated Reqwest operations.

use reqwest::header::HeaderMap;
use std::error::Error;
use std::future::Future;
use std::panic::{catch_unwind, AssertUnwindSafe};

/// Safe metadata from an observed HTTP operation. It contains no request or response body.
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct ValioCallDiagnostic {
    /// The operation identifier from the generator's intermediate representation.
    pub operation_id: &'static str,
    /// The HTTP method declared for the operation.
    pub method: &'static str,
    /// The OpenAPI path template.
    pub path: &'static str,
    /// The HTTP status when response headers have been received.
    pub status: Option<u16>,
    /// A UUID from X-Request-Id when available.
    pub request_id: Option<String>,
    /// A UUID from the response's X-Response-Id when available.
    pub response_id: Option<String>,
    /// A trace identifier from X-Trace-Id or traceparent when available.
    pub trace_id: Option<String>,
    /// The stage of the operation that produced the event.
    pub stage: &'static str,
    /// The event code within that stage.
    pub code: &'static str,
}

/// The synchronous observer for one generated call.
pub type ValioDiagnosticObserver<'a> = dyn Fn(ValioCallDiagnostic) + Sync + 'a;

pub(crate) struct Call<'a> {
    operation_id: &'static str,
    method: &'static str,
    path: &'static str,
    status: Option<u16>,
    ids: Correlation,
    observer: Option<&'a ValioDiagnosticObserver<'a>>,
    waiting: bool,
}

impl<'a> Call<'a> {
    pub(crate) fn new(
        operation_id: &'static str,
        method: &'static str,
        path: &'static str,
        observer: Option<&'a ValioDiagnosticObserver<'a>>,
    ) -> Self {
        Self { operation_id, method, path, status: None, ids: Correlation::default(), observer, waiting: false }
    }

    fn report(&self, stage: &'static str, code: &'static str) {
        if let Some(observer) = self.observer {
            let event = ValioCallDiagnostic {
                operation_id: self.operation_id,
                method: self.method,
                path: self.path,
                status: self.status,
                request_id: self.ids.request_id.clone(),
                response_id: self.ids.response_id.clone(),
                trace_id: self.ids.trace_id.clone(),
                stage,
                code,
            };
            // An observer's unwind must not replace the operation's result.
            let _ = catch_unwind(AssertUnwindSafe(|| observer(event)));
        }
    }

    pub(crate) fn validate_request(&self, builder: reqwest::RequestBuilder) -> Result<reqwest::RequestBuilder, reqwest::Error> {
        let (client, request) = builder.build_split();
        request.map(|request| reqwest::RequestBuilder::from_parts(client, request)).map_err(|error| {
            self.report("request-validation", "request_validation_failed");
            error.without_url()
        })
    }

    pub(crate) async fn send(&mut self, builder: reqwest::RequestBuilder) -> Result<reqwest::Response, reqwest::Error> {
        let (client, request) = builder.build_split();
        let request = request.map_err(|error| {
            self.report("request-serialization", "request_serialization_failed");
            error.without_url()
        })?;
        if self.observer.is_some() {
            self.ids.read(request.headers(), false);
        }
        self.report("transport", "request_sent");
        self.waiting = true;
        let result = client.execute(request).await;
        self.waiting = false;
        match result {
            Ok(response) => {
                self.status = Some(response.status().as_u16());
                if self.observer.is_some() {
                    self.ids.read(response.headers(), true);
                }
                self.report("response-receive", "response_received");
                Ok(response)
            }
            Err(error) => {
                if error.is_timeout() {
                    self.report("transport", "timeout");
                } else if error.is_builder() {
                    self.report("request-validation", "request_validation_failed");
                } else {
                    self.report("transport", "transport_failed");
                }
                Err(error.without_url())
            }
        }
    }

    pub(crate) fn check_status(&self, response: reqwest::Response) -> Result<reqwest::Response, reqwest::Error> {
        response.error_for_status().map_err(|error| {
            self.report("http", "http_error");
            error.without_url()
        })
    }

    pub(crate) async fn read<T>(
        &mut self,
        receive: impl Future<Output = Result<T, reqwest::Error>>,
        json: bool,
    ) -> Result<T, reqwest::Error> {
        self.waiting = true;
        let result = receive.await;
        self.waiting = false;
        result.map_err(|error| {
            if error.is_timeout() {
                self.report("transport", "timeout");
            } else if json {
                match json_error_category(&error) {
                    Some(serde_json::error::Category::Syntax | serde_json::error::Category::Eof) => {
                        self.report("response-json", "invalid_json");
                    }
                    Some(serde_json::error::Category::Data) => {
                        self.report("response-validation", "response_validation_failed");
                    }
                    Some(serde_json::error::Category::Io) => {
                        self.report("response-processing", "response_processing_failed");
                    }
                    None => self.report("response-receive", "response_receive_failed"),
                }
            } else {
                self.report("response-receive", "response_receive_failed");
            }
            error.without_url()
        })
    }
}

impl Drop for Call<'_> {
    fn drop(&mut self) {
        if self.waiting && !std::thread::panicking() {
            self.report("transport", "cancelled");
        }
    }
}

fn json_error_category(error: &reqwest::Error) -> Option<serde_json::error::Category> {
    let mut source = error.source();
    while let Some(cause) = source {
        if let Some(json) = cause.downcast_ref::<serde_json::Error>() {
            return Some(json.classify());
        }
        source = cause.source();
    }
    None
}

#[derive(Default)]
struct Correlation {
    request_id: Option<String>,
    response_id: Option<String>,
    trace_id: Option<String>,
}

impl Correlation {
    fn read(&mut self, headers: &HeaderMap, response: bool) {
        if let Some(request_id) = header(headers, "x-request-id").filter(|value| uuid(value)) {
            self.request_id = Some(request_id.to_owned());
        }
        if response {
            self.response_id = header(headers, "x-response-id").filter(|value| uuid(value)).map(str::to_owned);
        }
        let trace_id = header(headers, "x-trace-id").filter(|value| hex_id(value, 32))
            .or_else(|| header(headers, "traceparent").and_then(traceparent_id));
        if let Some(trace_id) = trace_id {
            self.trace_id = Some(trace_id.to_owned());
        }
    }
}

fn header<'a>(headers: &'a HeaderMap, name: &'static str) -> Option<&'a str> {
    let value = headers.get(name)?;
    if value.is_sensitive() || headers.get_all(name).iter().nth(1).is_some() {
        return None;
    }
    value.to_str().ok()
}

fn uuid(value: &str) -> bool {
    value.len() == 36
        && value.bytes().enumerate().all(|(index, ch)| match index {
            8 | 13 | 18 | 23 => ch == b'-',
            _ => ch.is_ascii_hexdigit(),
        })
        && value.bytes().any(|ch| ch != b'0' && ch != b'-')
}

fn hex_id(value: &str, len: usize) -> bool {
    value.len() == len && value.bytes().all(|ch| ch.is_ascii_hexdigit()) && value.bytes().any(|ch| ch != b'0')
}

fn traceparent_id(value: &str) -> Option<&str> {
    let mut parts = value.split('-');
    let version = parts.next()?;
    let trace_id = parts.next()?;
    let span_id = parts.next()?;
    let flags = parts.next()?;
    let hex_byte = |part: &str| part.len() == 2 && part.bytes().all(|ch| ch.is_ascii_hexdigit());
    if parts.next().is_none() && hex_byte(version) && !version.eq_ignore_ascii_case("ff") && hex_byte(flags)
        && hex_id(trace_id, 32) && hex_id(span_id, 16)
    {
        Some(trace_id)
    } else {
        None
    }
}

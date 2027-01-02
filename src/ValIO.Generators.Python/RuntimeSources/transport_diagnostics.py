"""HTTPX diagnostics for a single generated operation. Only the event is safe to log."""
from __future__ import annotations

import asyncio
import math
import re
import time
from collections.abc import Callable, Mapping
from concurrent.futures import CancelledError
from email.utils import format_datetime, parsedate_to_datetime
from types import MappingProxyType
from typing import Literal, NamedTuple

import httpx
from pydantic import ValidationError

ValioObserver = Callable[[Mapping[str, str | int]], None]


class ValioCallFailure(NamedTuple):
    """Safe metadata attached to the original exception without its request, body or message."""

    operationId: str
    method: str
    path: str
    stage: Literal["request-validation", "request-serialization", "transport", "response-receive", "http",
                   "response-json", "response-validation", "response-processing"]
    code: Literal["request_validation_failed", "request_serialization_failed", "transport_failed", "cancelled",
                  "timeout", "response_receive_failed", "http_error", "invalid_json", "response_validation_failed",
                  "response_processing_failed"]
    status: int | None = None
    requestId: str | None = None
    responseId: str | None = None
    traceId: str | None = None
    retryAfterSeconds: int | None = None


def valio_failure(error: BaseException) -> ValioCallFailure | None:
    """Return only the typed diagnostic if the exception supports attached metadata."""
    try:
        failure = vars(error).get("_valio_failure")
    except Exception:
        return None
    return failure if isinstance(failure, ValioCallFailure) else None


_UUID = re.compile(r"(?!00000000-0000-0000-0000-000000000000)[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}", re.I)
_TRACE = re.compile(r"(?!0{32})[a-f0-9]{32}", re.I)
_PARENT = re.compile(r"(?!ff)[a-f0-9]{2}-([a-f0-9]{32})-(?!0{16}-)[a-f0-9]{16}-[a-f0-9]{2}", re.I)


def _ids(request: object, response: object, trace: object) -> dict[str, str]:
    result = {}
    for key, value, pattern in (("requestId", request, _UUID), ("responseId", response, _UUID), ("traceId", trace, _TRACE)):
        if type(value) is str and pattern.fullmatch(value):
            result[key] = value
    return result


def _headers(headers: httpx.Headers, *, response: bool = False) -> dict[str, str]:
    trace = headers.get("x-trace-id")
    if not _TRACE.fullmatch(trace or "") and (parent := _PARENT.fullmatch(headers.get("traceparent", ""))):
        trace = parent[1]
    return _ids(headers.get("x-request-id"), headers.get("x-response-id") if response else None, trace)


def _http_date(value: str | None) -> float | None:
    if value is None or len(value) != 29:
        return None
    try:
        parsed = parsedate_to_datetime(value)
        if format_datetime(parsed, usegmt=True) == value:
            return parsed.timestamp()
    except (ValueError, TypeError, OverflowError, OSError):
        pass
    return None


def _retry_after(headers: httpx.Headers) -> int | None:
    value = headers.get("retry-after", "")
    if re.fullmatch(r"[0-9]{1,16}", value):
        seconds = int(value)
        return seconds if seconds <= 9_007_199_254_740_991 else None
    target = _http_date(value)
    if target is None:
        return None
    source = _http_date(headers.get("date"))
    return max(0, math.ceil(target - (time.time() if source is None else source)))


class ValioCall:
    """Keep immutable observer snapshots separate from HTTPX requests, responses and native exceptions."""

    def __init__(self, operation_id: str, method: str, path: str, observer: ValioObserver | None):
        self._observer = observer
        self._context: dict[str, str | int] = {
            "operationId": operation_id, "method": method, "path": path,
        }
        self._phase = ("request-validation", "request_validation_failed")

    def _report(self, stage: str, code: str) -> None:
        if self._observer is None:
            return
        try:
            self._observer(MappingProxyType({**self._context, "stage": stage, "code": code}))
        except (Exception, asyncio.CancelledError):
            # A synchronous observer cannot cancel, retry or change an operation.
            pass

    def serializing(self) -> None:
        self._phase = ("request-serialization", "request_serialization_failed")

    def sending(self, client: httpx.Client | httpx.AsyncClient | httpx.Request,
                headers: Mapping[str, str] | None = None) -> None:
        self._phase = ("transport", "transport_failed")
        if self._observer is None:
            return
        try:
            # This is the handoff to the native verb. Auth, redirects and hooks may replace these headers.
            outgoing = httpx.Headers(client.headers)
            if headers:
                outgoing.update(headers)
            self._context.update(_headers(outgoing))
        except Exception:
            pass
        self._report("transport", "request_sent")

    def _sent_ids(self, exchange: httpx.Response | httpx.RequestError) -> None:
        # A removed or invalid ID must never fall back to a value from before the request hooks.
        self._context.pop("requestId", None)
        self._context.pop("traceId", None)
        try:
            self._context.update(_headers(exchange.request.headers))
        except Exception:
            pass

    def received(self, response: httpx.Response) -> None:
        self._sent_ids(response)
        try:
            if isinstance(response.status_code, int) and 100 <= response.status_code <= 599:
                self._context["status"] = int(response.status_code)
            self._context.update(_headers(response.headers, response=True))
            if (retry := _retry_after(response.headers)) is not None:
                self._context["retryAfterSeconds"] = retry
        except Exception:
            # Custom HTTPX responses can lack a request or expose malformed metadata.
            pass
        self._report("response-receive", "response_received")
        self._phase = ("response-processing", "response_processing_failed")

    def parsing(self) -> None:
        self._phase = ("response-json", "invalid_json")

    def validating(self, payload: object) -> None:
        if type(payload) is dict:
            ids = _ids(payload.get("requestId"), payload.get("responseId"), payload.get("traceId"))
            for key, value in ids.items():
                self._context.setdefault(key, value)
        self._phase = ("response-validation", "response_validation_failed")

    def failure(self, error: BaseException) -> None:
        stage, code = self._phase
        if stage == "transport" and isinstance(error, httpx.RequestError):
            self._sent_ids(error)
        if isinstance(error, (asyncio.CancelledError, CancelledError)):
            stage, code = "transport", "cancelled"
        elif isinstance(error, (httpx.TimeoutException, TimeoutError)):
            stage, code = "transport", "timeout"
        elif stage == "transport" and isinstance(error, (httpx.InvalidURL, UnicodeEncodeError)):
            stage, code = "request-serialization", "request_serialization_failed"
        elif isinstance(error, httpx.HTTPStatusError):
            if stage == "transport":
                # A caller-installed HTTPX hook may raise before the verb returns.
                self.received(error.response)
            stage, code = "http", "http_error"
        elif isinstance(error, (httpx.ReadError, httpx.RemoteProtocolError, httpx.DecodingError, httpx.ResponseNotRead)):
            stage, code = "response-receive", "response_receive_failed"
        elif (stage == "response-validation" and not isinstance(error, (ValidationError, ValueError))) or (
            stage == "response-json" and not isinstance(error, ValueError)
        ):
            stage, code = "response-processing", "response_processing_failed"
        try:
            vars(error)["_valio_failure"] = ValioCallFailure(**self._context, stage=stage, code=code)
        except Exception:
            # Custom exceptions may restrict access to their instance dictionary.
            pass
        self._report(stage, code)

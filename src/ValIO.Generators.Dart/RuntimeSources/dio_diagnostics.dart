import 'dart:async';
import 'dart:typed_data';

import 'package:dio/dio.dart';

/// Receives diagnostic metadata. Observer errors are isolated from the call.
typedef ValioDiagnosticObserver = FutureOr<void> Function(ValioCallDiagnostic);

/// Safe metadata from one HTTP operation and the currently observed attempt.
class ValioCallDiagnostic {
  const ValioCallDiagnostic._(
    this.operationId,
    this.method,
    this.path,
    this.stage,
    this.code, {
    this.status,
    this.requestId,
    this.responseId,
    this.traceId,
    this.retryAfterSeconds,
  });

  final String operationId;
  final String method;
  final String path;
  final String stage;
  final String code;
  final int? status;
  final String? requestId;
  final String? responseId;
  final String? traceId;
  final int? retryAfterSeconds;
}

enum _Phase {
  requestValidation('request-validation', 'request_validation_failed'),
  requestSerialization('request-serialization', 'request_serialization_failed'),
  transport('transport', 'transport_failed'),
  responseReceive('response-receive', 'response_receive_failed'),
  responseJson('response-json', 'invalid_json'),
  responseValidation('response-validation', 'response_validation_failed'),
  responseProcessing('response-processing', 'response_processing_failed');

  const _Phase(this.stage, this.code);

  final String stage;
  final String code;
}

const _markerKey = 'valio.dio.diagnostic-call';
final _calls = <int, ValioDioCall>{};
int _nextCall = 0;
final _uuidPattern = RegExp(r'^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$', caseSensitive: false);
final _traceIdPattern = RegExp(r'^[a-f0-9]{32}$', caseSensitive: false);
final _traceParentPattern = RegExp(r'^([a-f0-9]{2})-([a-f0-9]{32})-([a-f0-9]{16})-[a-f0-9]{2}$', caseSensitive: false);
final _decimalPattern = RegExp(r'^[0-9]+$');

/// Tracks an operation without changing Dio's validation, decoding, or errors.
class ValioDioCall {
  ValioDioCall(this._operationId, this._method, String path, this._observer)
      : _path = path.split(RegExp(r'[?#]')).first;

  final String _operationId;
  final String _method;
  final String _path;
  ValioDiagnosticObserver? _observer;
  _Phase _phase = _Phase.requestValidation;
  int? _marker;
  String? _extraKey;
  bool _closed = false;
  bool _received = false;
  bool _httpReported = false;
  bool _streamFailed = false;
  int? _status;
  String? _requestId;
  String? _responseId;
  String? _traceId;
  int? _retryAfterSeconds;

  /// Marks the generated request preparation after its validation has passed.
  void serializing() => _phase = _Phase.requestSerialization;

  /// Preserves the original Dio and adds an opaque marker to this request only.
  Options? options(Dio dio, [Options? native]) {
    if (_observer != null) {
      try {
        final adapter = dio.httpClientAdapter;
        if (adapter is! _DiagnosticAdapter) {
          dio.httpClientAdapter = _DiagnosticAdapter(adapter);
        }
        final transformer = dio.transformer;
        if (transformer is! _DiagnosticTransformer) {
          dio.transformer = _DiagnosticTransformer(transformer);
        }
        final marker = _marker ??= ++_nextCall;
        var key = _markerKey;
        final existing = dio.options.extra;
        final local = native?.extra;
        while (existing.containsKey(key) || (local?.containsKey(key) ?? false)) {
          key = '$key.$marker';
        }
        _extraKey = key;
        final options = (native ?? Options()).copyWith(extra: {...?local, key: marker});
        _calls[marker] = this;
        return options;
      } catch (_) {
        // A custom Dio implementation may disallow replacing its components.
      }
    }
    return native;
  }

  /// Reads the effective response if Dio returned it through an interceptor.
  void complete(Response<dynamic> response) {
    if (_observer == null) return;
    try {
      if (!_received) {
        _readRequest(response.requestOptions.headers);
        _receive(response.statusCode, response.headers.map);
        _decoded(response.data);
      }
      _reportHttp();
    } catch (_) {
      // Metadata from user-provided response objects is best effort.
    }
    _phase = _Phase.responseProcessing;
  }

  /// Marks the start of generated checks of the decoded response value.
  void validating() => _phase = _Phase.responseValidation;

  /// Reports a terminal failure while the caller rethrows its original error.
  void failure(Object cause) {
    if (_observer == null) return;
    if (cause is DioException) {
      DioExceptionType? kind;
      try {
        kind = cause.type;
        _readRequest(cause.requestOptions.headers);
        final response = cause.response;
        if (!_received && response != null) {
          _receive(response.statusCode, response.headers.map);
          _decoded(response.data);
        }
      } catch (_) {
        // Custom error objects may not expose readable metadata.
      }
      switch (kind) {
        case DioExceptionType.cancel:
          _reportHttp();
          _report('transport', 'cancelled');
          return;
        case DioExceptionType.connectionTimeout:
        case DioExceptionType.sendTimeout:
        case DioExceptionType.receiveTimeout:
          _reportHttp();
          _report('transport', 'timeout');
          return;
        case DioExceptionType.connectionError:
        case DioExceptionType.badCertificate:
          _reportHttp();
          _report('transport', 'transport_failed');
          return;
        case DioExceptionType.badResponse:
          _reportHttp(rejected: true);
          return;
        default:
          break;
      }
    }
    _reportHttp();
    _report(_phase.stage, _phase.code);
  }

  /// Prevents delayed transport activity after the generated method returns.
  void finish() {
    _closed = true;
    _calls.remove(_marker);
    _observer = null;
  }

  void _start(RequestOptions options, _Phase phase) {
    _phase = phase;
    _received = false;
    _httpReported = false;
    _streamFailed = false;
    _status = null;
    _requestId = null;
    _responseId = null;
    _traceId = null;
    _retryAfterSeconds = null;
    try {
      _readRequest(options.headers);
    } catch (_) {
      // Custom options may override header access.
    }
  }

  void _readRequest(Map<String, dynamic> headers) {
    _requestId ??= _uuid(_header(headers, 'x-request-id'));
    _traceId ??= _trace(headers);
  }

  void _receive(int? status, Map<String, List<String>> headers) {
    if (_closed) return;
    _phase = _Phase.responseReceive;
    _received = true;
    _status = status != null && status >= 100 && status <= 599 ? status : null;
    _requestId = _uuid(_header(headers, 'x-request-id')) ?? _requestId;
    _responseId = _uuid(_header(headers, 'x-response-id'));
    _traceId = _trace(headers) ?? _traceId;
    final retry = _header(headers, 'retry-after');
    if (retry != null && retry.length <= 16 && _decimalPattern.stringMatch(retry) == retry) {
      final seconds = int.tryParse(retry);
      if (seconds != null && seconds <= 9007199254740991) {
        _retryAfterSeconds = seconds;
      }
    }
    _report('response-receive', 'response_received');
  }

  void _decoded(Object? data) {
    if (_closed) return;
    // Only three known top-level keys, and only identifiers of supported shapes.
    if (data is Map<String, dynamic>) {
      try {
        _requestId ??= _uuid(data['requestId']);
        _responseId ??= _uuid(data['responseId']);
        _traceId ??= _traceIdValue(data['traceId']);
      } catch (_) {
        // A user-supplied map may implement custom accessors.
      }
    }
    _phase = _Phase.responseProcessing;
    _reportHttp();
  }

  void _reportHttp({bool rejected = false}) {
    final status = _status;
    if (_httpReported || (!rejected && (status == null || (status >= 200 && status < 300)))) return;
    _httpReported = true;
    _report('http', 'http_error');
  }

  void _report(String stage, String code) {
    final observer = _observer;
    if (_closed || observer == null) return;
    final diagnostic = ValioCallDiagnostic._(
      _operationId, _method, _path, stage, code,
      status: _status,
      requestId: _requestId,
      responseId: _responseId,
      traceId: _traceId,
      retryAfterSeconds: _retryAfterSeconds,
    );
    Future<void>.sync(() => observer(diagnostic)).ignore();
  }
}

ValioDioCall? _activeCall(RequestOptions options) {
  try {
    final extra = options.extra;
    final direct = extra[_markerKey];
    final call = direct is int ? _calls[direct] : null;
    if (call?._extraKey == _markerKey) return call;
    for (final entry in extra.entries) {
      final marker = entry.value;
      if (marker is! int || !entry.key.startsWith('$_markerKey.')) continue;
      final fallback = _calls[marker];
      if (fallback?._extraKey == entry.key) return fallback;
    }
    return null;
  } catch (_) {
    return null;
  }
}

/// Observes the native adapter's actual sends and received response headers.
class _DiagnosticAdapter implements HttpClientAdapter {
  _DiagnosticAdapter(this._delegate);

  final HttpClientAdapter _delegate;

  @override
  Future<ResponseBody> fetch(
    RequestOptions options,
    Stream<Uint8List>? requestStream,
    Future<void>? cancelFuture,
  ) {
    final call = _activeCall(options);
    if (call == null) return _delegate.fetch(options, requestStream, cancelFuture);
    return _fetch(call, options, requestStream, cancelFuture);
  }

  Future<ResponseBody> _fetch(
    ValioDioCall call,
    RequestOptions options,
    Stream<Uint8List>? requestStream,
    Future<void>? cancelFuture,
  ) async {
    call._start(options, _Phase.transport);
    call._report('transport', 'request_sent');
    final response = await _delegate.fetch(options, requestStream, cancelFuture);
    try {
      call._receive(response.statusCode, response.headers);
      if (!call._closed && options.responseType != ResponseType.stream) {
        response.stream = response.stream.transform(StreamTransformer<Uint8List, Uint8List>.fromHandlers(
          handleError: (Object error, StackTrace stack, EventSink<Uint8List> sink) {
            call._streamFailed = true;
            call._phase = _Phase.responseReceive;
            sink.addError(error, stack);
          },
        ));
      }
    } catch (_) {
      // Keep native handling for adapters with custom response accessors.
    }
    return response;
  }

  @override
  void close({bool force = false}) => _delegate.close(force: force);
}

/// Tracks the configured transformer's work without substituting a JSON parser.
class _DiagnosticTransformer extends Transformer {
  _DiagnosticTransformer(this._delegate);

  final Transformer _delegate;

  @override
  Future<String> transformRequest(RequestOptions options) {
    _activeCall(options)?._start(options, _Phase.requestSerialization);
    return _delegate.transformRequest(options);
  }

  @override
  Future<dynamic> transformResponse(RequestOptions options, ResponseBody response) {
    final call = _activeCall(options);
    if (call == null) return _delegate.transformResponse(options, response);
    return _transform(call, options, response);
  }

  Future<dynamic> _transform(
    ValioDioCall call,
    RequestOptions options,
    ResponseBody response,
  ) async {
    try {
      final data = await _delegate.transformResponse(options, response);
      call._decoded(data);
      return data;
    } catch (error) {
      if (!call._streamFailed) {
        call._phase = _Phase.responseProcessing;
        try {
          final cause = error is DioException ? error.error : error;
          final mediaType = _header(response.headers, 'content-type')?.split(';').first.trim().toLowerCase();
          final json = options.responseType == ResponseType.json &&
              mediaType != null &&
              (mediaType == 'application/json' || mediaType == 'text/json' || mediaType.endsWith('+json'));
          if (json && cause is FormatException) call._phase = _Phase.responseJson;
        } catch (_) {
          // Classification must preserve the original transformer error.
        }
      }
      call._reportHttp();
      rethrow;
    }
  }
}

String? _header(Map<String, dynamic> headers, String name) {
  try {
    for (final entry in headers.entries) {
      if (entry.key.toLowerCase() != name) continue;
      final value = entry.value;
      if (value is String) return value;
      if (value is List<String> && value.length == 1) return value.single;
      return null;
    }
  } catch (_) {
    // Custom header containers are treated as unavailable.
  }
  return null;
}

String? _uuid(Object? value) => value is String &&
        value.length == 36 &&
        value != '00000000-0000-0000-0000-000000000000' &&
        _uuidPattern.hasMatch(value)
    ? value : null;

String? _traceIdValue(Object? value) => value is String &&
        value.length == 32 &&
        value != '00000000000000000000000000000000' &&
        _traceIdPattern.hasMatch(value)
    ? value : null;

String? _trace(Map<String, dynamic> headers) {
  final explicit = _traceIdValue(_header(headers, 'x-trace-id'));
  if (explicit != null) return explicit;
  final parent = _header(headers, 'traceparent');
  if (parent == null || parent.length != 55) return null;
  final match = _traceParentPattern.firstMatch(parent);
  if (match == null || match[1]?.toLowerCase() == 'ff' || match[3] == '0000000000000000') return null;
  return _traceIdValue(match[2]);
}

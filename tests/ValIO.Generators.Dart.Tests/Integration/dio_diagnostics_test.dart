import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

import 'package:dio/dio.dart';

import 'api/entries_service.dart';
import 'runtime/dio_diagnostics.dart';

const secret = 'private-request-and-response-value';
const requestId = '44d9f524-bf16-42c5-97e2-90e7ce171772';
const responseId = '43a1ad63-516b-4daa-8de0-bc0d61f87acf';
const traceId = '9126fe0afbf99381d415c42b15b3c10d';

void check(bool condition, String details) {
  if (!condition) throw StateError(details);
}

Future<Object> failure(Future<void> Function() invoke) async {
  try {
    await invoke();
  } catch (error) {
    return error;
  }
  throw StateError('Expected operation to fail.');
}

ResponseBody reply(int status, String body, [Map<String, List<String>>? headers]) =>
    ResponseBody.fromString(body, status, headers: {
      'content-type': ['application/json'],
      ...?headers,
    });

class TestAdapter implements HttpClientAdapter {
  Future<ResponseBody> Function(RequestOptions) handle = (_) async => reply(204, '');
  int sends = 0;
  bool closed = false;

  @override
  Future<ResponseBody> fetch(
    RequestOptions options,
    Stream<Uint8List>? requestStream,
    Future<void>? cancelFuture,
  ) {
    sends++;
    return handle(options);
  }

  @override
  void close({bool force = false}) => closed = true;
}

class TestTransformer extends Transformer {
  final Transformer delegate;
  final Object native;
  bool failRequest = false;
  bool failResponse = false;

  TestTransformer(this.delegate, this.native);

  @override
  Future<String> transformRequest(RequestOptions options) {
    if (failRequest) throw native;
    return delegate.transformRequest(options);
  }

  @override
  Future<dynamic> transformResponse(RequestOptions options, ResponseBody body) {
    if (failResponse) throw native;
    return delegate.transformResponse(options, body);
  }
}

Future<void> main() async {
  final dio = Dio(BaseOptions(baseUrl: 'https://example.invalid'));
  final adapter = TestAdapter();
  final events = <ValioCallDiagnostic>[];
  final service = EntriesService(dio, onValioDiagnostic: (event) async {
    events.add(event);
    throw StateError('observer failure');
  });
  final native = StateError(secret);
  final transformer = TestTransformer(dio.transformer, native);
  dio.httpClientAdapter = adapter;
  dio.transformer = transformer;
  dio.options.extra['valio.dio.diagnostic-call'] = 'application-value';
  dio.interceptors.add(InterceptorsWrapper(onRequest: (options, handler) {
    // Interceptors can serialize extras and preserve the marker across a clone.
    final extra = jsonDecode(jsonEncode(options.extra)) as Map<String, dynamic>;
    check(extra['valio.dio.diagnostic-call'] == 'application-value', 'The marker replaced an application extra');
    handler.next(options.copyWith(extra: extra));
  }));
  dio.options.headers.addAll({
    'Authorization': 'Bearer $secret',
    'X-Request-ID': requestId,
    'traceparent': '00-$traceId-7654fedcba098765-01',
  });

  void codes(String expected) {
    final actual = events.map((event) => event.code).join(',');
    check(actual == expected, 'Expected $expected, received $actual');
    for (final event in events) {
      check(![event.operationId, event.method, event.path, event.stage, event.code,
        event.requestId, event.responseId, event.traceId].whereType<String>()
          .any((value) => value.contains(secret)), 'An event contains private data');
    }
  }

  check(await failure(() => service.getEntry(entryId: 'x')) is ArgumentError, 'Request validation changed error');
  codes('request_validation_failed');
  check(adapter.sends == 0 && events.single.status == null, 'Validation sent a request');

  events.clear();
  await service.ping();
  codes('request_sent,response_received');
  check(events.last.status == 204 && events.last.operationId == 'ping' && events.last.method == 'POST', 'Missing no-content metadata');
  final installedAdapter = dio.httpClientAdapter;
  final installedTransformer = dio.transformer;
  await dio.get<dynamic>('/unrelated');
  await EntriesService(dio).ping();
  codes('request_sent,response_received');
  events.clear();
  await service.requestOptions();
  codes('request_sent,response_received');
  check(events.last.method == 'OPTIONS' && identical(installedAdapter, dio.httpClientAdapter) &&
      identical(installedTransformer, dio.transformer), 'The wrapper was reinstalled or the HTTP method changed');

  events.clear();
  transformer.failRequest = true;
  final encoding = await failure(() => service.ping(body: secret));
  check(encoding is DioException && identical(encoding.error, native), 'Serialization changed native error');
  codes('request_serialization_failed');
  transformer.failRequest = false;

  events.clear();
  adapter.handle = (_) async => reply(200, '{bad-json');
  final json = await failure(() => service.getEntry(entryId: secret, queryValue: secret));
  check(json is DioException && json.error is FormatException, 'Dio no longer owns JSON decoding');
  codes('request_sent,response_received,invalid_json');
  check(events.last.status == 200 && events.last.operationId == 'getEntry' &&
      events.last.path == '/entries/{entry-id}' && events.last.requestId == requestId &&
      events.last.traceId == traceId, 'Did not retain safe request correlation and path');

  events.clear();
  adapter.handle = (_) async => reply(200, '{"label":"$secret"}');
  check(await failure(() => service.getEntry(entryId: secret)) is FormatException, 'Response validation changed error');
  codes('request_sent,response_received,response_validation_failed');

  events.clear();
  transformer.failResponse = true;
  final processing = await failure(() => service.getEntry(entryId: secret));
  check(processing is DioException && identical(processing.error, native), 'Response processing changed error');
  codes('request_sent,response_received,response_processing_failed');
  transformer.failResponse = false;

  events.clear();
  adapter.handle = (_) async => ResponseBody(Stream<Uint8List>.error(native), 200);
  final receive = await failure(() => service.getEntry(entryId: secret));
  check(receive is DioException && identical(receive.error, native), 'Response stream changed error');
  codes('request_sent,response_received,response_receive_failed');

  events.clear();
  adapter.handle = (_) async => reply(429, '{"responseId":"$responseId","raw":"$secret"}', {
    'set-cookie': [secret],
    'x-response-id': [secret],
    'retry-after': ['5'],
  });
  final http = await failure(() => service.getEntry(entryId: secret));
  check(http is DioException && http.type == DioExceptionType.badResponse && http.response?.statusCode == 429,
      'Dio status handling changed');
  codes('request_sent,response_received,http_error');
  check(events.last.responseId == responseId && events.last.retryAfterSeconds == 5 && events.last.status == 429,
      'Missing safe HTTP metadata');

  for (final kind in [DioExceptionType.receiveTimeout, DioExceptionType.cancel, DioExceptionType.connectionError]) {
    events.clear();
    DioException? error;
    adapter.handle = (options) async => throw (error = DioException(requestOptions: options, type: kind, error: native));
    check(identical(await failure(service.ping), error), 'Native $kind exception changed');
    final code = kind == DioExceptionType.receiveTimeout ? 'timeout' :
        kind == DioExceptionType.cancel ? 'cancelled' : 'transport_failed';
    codes('request_sent,$code');
    check(events.last.status == null && events.last.requestId == requestId, '$kind leaked a prior response');
  }

  events.clear();
  var attempt = 0;
  adapter.handle = (_) async => ++attempt == 1
      ? reply(503, '', {'x-response-id': [responseId], 'retry-after': ['5']})
      : reply(204, '');
  dio.interceptors.add(InterceptorsWrapper(onError: (error, handler) async {
    if (error.response?.statusCode == 503) {
      handler.resolve(await dio.fetch<dynamic>(error.requestOptions));
      return;
    }
    handler.next(error);
  }));
  await service.ping();
  codes('request_sent,response_received,http_error,request_sent,response_received');
  check(events[3].status == null && events[3].responseId == null && events[3].retryAfterSeconds == null,
      'Retry carried the previous response metadata');
  dio.close();
  check(adapter.closed, 'Dio no longer closes the original adapter');
}

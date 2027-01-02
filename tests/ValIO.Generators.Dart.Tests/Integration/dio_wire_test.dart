import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

import 'package:dio/dio.dart';

import 'api/review_service.dart';

void check(bool condition, String details) {
  if (!condition) throw StateError(details);
}

bool sameBytes(List<int> first, List<int> second) {
  if (first.length != second.length) return false;
  for (var index = 0; index < first.length; index++) {
    if (first[index] != second[index]) return false;
  }
  return true;
}

class WireAdapter implements HttpClientAdapter {
  final payload = Uint8List.fromList([0, 245, 128, 255, 1]);
  int nextStatus = 200;
  bool emptyJson = false;
  late RequestOptions lastRequest;

  @override
  Future<ResponseBody> fetch(
    RequestOptions options,
    Stream<Uint8List>? requestStream,
    Future<void>? cancelFuture,
  ) async {
    lastRequest = options;
    final outgoing = await requestStream?.expand((chunk) => chunk).toList();
    switch (options.path) {
      case '/raw':
      case '/raw-string':
        check(options.responseType == ResponseType.bytes, 'Dio did not request raw bytes');
        return ResponseBody.fromBytes(payload, 200, headers: {'content-type': ['application/octet-stream']});
      case '/text':
        check(options.responseType == ResponseType.plain, 'Dio did not request plain text');
        return ResponseBody.fromString('Olá', 200, headers: {'content-type': ['text/plain']});
      case '/binary':
        check(options.method == 'POST' && options.contentType == 'application/octet-stream', 'Wrong binary request media');
        check(identical(options.data, payload) && outgoing != null && sameBytes(outgoing, payload), 'Dio changed the binary body');
        return ResponseBody.fromString('', 204);
      case '/write-text':
        check(options.method == 'POST' && options.contentType == 'text/plain; charset=utf-8', 'Wrong text request media');
        check(options.headers['body'] == 'header value', 'Body argument shadowed a declared header');
        check(outgoing != null && sameBytes(outgoing, utf8.encode('Olá')), 'Text was not sent as raw UTF-8');
        return ResponseBody.fromString('', 204);
      case '/maybe':
      case '/range':
      case '/typed-range':
        return ResponseBody.fromString((nextStatus == 200 || nextStatus == 201) && !emptyJson ? '42' : '', nextStatus,
            headers: {'content-type': ['application/json']});
      default:
        if (options.path.startsWith('/batch/')) {
          check(options.uri.toString() ==
              'https://example.invalid/batch/a%2Fb/part-a%2Cb,%2F%3F%23%25,%C3%A9,a.b/x.a.b.c/y;codes=2;codes=5/batch-end',
              'Array values or OpenAPI separators were encoded incorrectly: ' + options.uri.toString());
          return ResponseBody.fromString('', 204);
        }
        final segments = options.uri.pathSegments;
        check(segments.length == 2 && segments.first == 'parameter', 'Path argument split into multiple segments');
        return ResponseBody.fromString('', 204);
    }
  }

  @override
  void close({bool force = false}) {}
}

Future<void> main(List<String> arguments) async {
  final dio = Dio(BaseOptions(baseUrl: 'https://example.invalid', headers: {'X-Configured': 'kept'}));
  final adapter = WireAdapter();
  dio.httpClientAdapter = adapter;
  final observed = arguments.contains('diagnostics');
  final events = <Object>[];
  final service = observed
      ? Function.apply(ReviewService.new, [dio], {#onValioDiagnostic: (Object event) async => events.add(event)}) as ReviewService
      : ReviewService(dio);
  try {
    final Uint8List binary = await service.raw();
    final Uint8List stringSchema = await service.rawString();
    check(sameBytes(binary, adapter.payload) && sameBytes(stringSchema, adapter.payload), 'Dio changed reply bytes');
    check(await service.plain() == 'Olá', 'Wrong plain-text reply');
    await service.writeData(body: adapter.payload);
    await service.writeText(headerBody: 'header value', body: 'Olá');
    final normalized = RequestOptions(baseUrl: 'https://example.invalid', path: '/x.a%2Eb.c').uri;
    check(normalized.toString() == 'https://example.invalid/x.a.b.c', 'Revisit the guard if Dio retains encoded dots');
    await service.batch(owner: 'a/b', items: ['a,b', '/?#%', 'é', 'a.b'], labels: ['a', 'b', 'c'], codes: [2, 5]);
    final before = adapter.lastRequest;
    events.clear();
    Object? rejected;
    try {
      await service.batch(owner: 'a/b', items: ['a,b', '/?#%', 'é', 'a.b'], labels: ['a.b', 'c'], codes: [2, 5]);
    } catch (error) {
      rejected = error;
    }
    check(rejected is ArgumentError && identical(before, adapter.lastRequest), 'Ambiguous labels reached the adapter');
    if (observed) {
      final dynamic failure = events.single;
      check(failure.code == 'request_validation_failed', 'Ambiguous label was not reported during validation');
    }

    final int? value = await service.maybe();
    check(value == 42, 'Wrong typed success');
    for (final status in [202, 204, 205]) {
      adapter.nextStatus = status;
      check(await service.maybe() == null, 'Bodyless $status did not return null');
      check(await service.range() == null, 'Bodyless 2XX did not apply to $status');
      check(await service.typedRange() == null, 'Typed 2XX overrode a bodyless status $status');
    }
    for (final status in [200, 201]) {
      adapter.nextStatus = status;
      check(await service.range() == 42, 'Bodyless 2XX hid a typed $status');
      check(await service.typedRange() == 42, 'Typed 2XX missed a typed $status');
    }
    adapter.nextStatus = 200;
    adapter.emptyJson = true;
    Object? failure;
    try {
      await service.maybe();
    } catch (error) {
      failure = error;
    }
    check(failure is FormatException, 'A bodyless alternative hid the missing 200 body');

    await service.echoParameter(key: 'key', xRequestId: 'identifier');
    final omitted = adapter.lastRequest;
    check(omitted.headers.keys.contains('X-Request-ID') && omitted.headers['X-Request-ID'] == 'identifier' &&
        omitted.headers['X-Configured'] == 'kept', 'Dio lost a declared or base header');
    check(!omitted.headers.containsKey('X-Optional') && !omitted.queryParameters.containsKey('q'), 'Optional null values reached Dio');
    const rawKey = 'a/b%? #é';
    await service.echoParameter(key: rawKey, xRequestId: 'identifier', xOptional: 'sent', q: '');
    check(adapter.lastRequest.headers['X-Optional'] == 'sent' && adapter.lastRequest.queryParameters['q'] == '',
        'An explicitly provided optional value was omitted');
    check(adapter.lastRequest.uri.pathSegments.last == rawKey &&
        adapter.lastRequest.uri.toString().contains('/parameter/a%2Fb%25%3F%20%23%C3%A9'),
        'The path argument was not escaped exactly once');
    check(!observed || events.isNotEmpty, 'The observed client did not invoke the observer');
  } finally {
    dio.close();
  }
}

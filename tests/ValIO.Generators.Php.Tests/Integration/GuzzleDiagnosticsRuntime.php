<?php

declare(strict_types=1);

use Fixtures\Demo\Api\ItemsApi;
use GuzzleHttp\Client;
use GuzzleHttp\Exception\ClientException;
use GuzzleHttp\Exception\ConnectException;
use GuzzleHttp\Exception\InvalidArgumentException as GuzzleInvalidArgument;
use GuzzleHttp\Exception\RequestException;
use GuzzleHttp\Handler\MockHandler;
use GuzzleHttp\HandlerStack;
use GuzzleHttp\Middleware;
use GuzzleHttp\Promise\CancellationException;
use GuzzleHttp\Psr7\Request;
use GuzzleHttp\Psr7\Response;

require $argv[1];
require $argv[2] . '/Runtime/GuzzleCallDiagnostics.php';
require $argv[2] . '/Api/ItemsApi.php';

function verify(bool $condition, string $failure): void
{
    if (!$condition) {
        throw new RuntimeException($failure);
    }
}

function capture(Closure $operation): Throwable
{
    try {
        $operation();
    } catch (Throwable $failure) {
        return $failure;
    }
    throw new RuntimeException('Expected an exception');
}

function api(array $queue, Closure $observer, array $config = [], array $middleware = []): ItemsApi
{
    $handler = HandlerStack::create(new MockHandler($queue));
    foreach ($middleware as $entry) {
        $handler->push($entry);
    }
    return new ItemsApi(new Client($config + ['handler' => $handler, 'base_uri' => 'https://private-host.invalid']), $observer);
}

$requestId = 'c65faf71-53d7-4e27-bab9-fceaed1edb81';
$responseId = '14db9d5d-33dc-4314-9aa3-f167a69ec28c';
$traceId = 'd4cda95b652f4a1592b449d5929fda1b';
$events = [];
$allEvents = [];
$observer = static function (array $event) use (&$events, &$allEvents): void {
    $events[] = $event;
    $allEvents[] = $event;
    $event['requestId'] = 'private-observer';
    throw new RuntimeException('private-observer');
};

$headersCalled = 0;
$statsCalled = 0;
$reply = new Response(200, [
    'X-Response-ID' => $responseId,
    'X-Trace-ID' => 'private-response-header',
    'Set-Cookie' => 'private-cookie',
    'Content-Type' => 'application/json',
], 'private-non-json-body');
$reply->getBody()->seek(2);
$client = api([$reply], $observer, [
    'headers' => [
        'X-Request-Id' => 'private-default',
        'Authorization' => 'private-auth',
        'traceparent' => "00-$traceId-eeeeeeeeeeeeeeee-01",
    ],
    'on_headers' => static function () use (&$headersCalled): void { ++$headersCalled; },
    'on_stats' => static function () use (&$statsCalled): void { ++$statsCalled; },
], [Middleware::mapRequest(static fn ($request) => $request->withHeader('x-request-id', $requestId))]);
verify($client->find(173) === $reply && $reply->getBody()->tell() === 2, 'PSR response body and identity');
verify($headersCalled === 1 && $statsCalled === 1, 'configured callbacks must both run');
verify(array_column($events, 'code') === ['request_sent', 'response_received'], 'successful transfer phases');
verify($events[0]['requestId'] === $requestId && $events[0]['traceId'] === $traceId, 'actual request correlation');
verify($events[1]['responseId'] === $responseId && $events[1]['traceId'] === $traceId && $events[1]['status'] === 200, 'response correlation');

$events = [];
verify(capture(static fn () => $client->find(0)) instanceof InvalidArgumentException, 'generated argument guard');
verify(array_column($events, 'code') === ['request_validation_failed'], 'validation precedes Guzzle');

$events = [];
$client = api([], $observer, ['body' => ['private-invalid-request']]);
verify(capture(static fn () => $client->find(173)) instanceof GuzzleInvalidArgument, 'native serialization exception');
verify(array_column($events, 'code') === ['request_serialization_failed'], 'serialization classification');

$events = [];
$reply = new Response(429, ['Retry-After' => '00015', 'X-Response-Id' => [$responseId, 'private-duplicate']]);
verify(api([$reply], $observer, ['http_errors' => false])->find(173) === $reply, 'permissive HTTP policy');
$diagnostic = end($events);
verify($diagnostic['code'] === 'http_error' && $diagnostic['status'] === 429 && $diagnostic['retryAfterSeconds'] === 15, 'returned HTTP error and retry delay');
verify(!isset($diagnostic['responseId']), 'duplicate correlation header rejected');

$events = [];
$reply = new Response(429, ['Date' => 'Wed, 21 Oct 2015 07:28:00 GMT', 'Retry-After' => 'Wed, 21 Oct 2015 07:28:15 GMT']);
$failure = capture(static fn () => api([$reply], $observer)->find(173));
verify($failure instanceof ClientException && $failure->getResponse() === $reply, 'native HTTP exception and response');
$diagnostic = end($events);
verify($diagnostic['code'] === 'http_error' && $diagnostic['retryAfterSeconds'] === 15, 'rejected HTTP error and HTTP-date retry delay');

$events = [];
$request = new Request('GET', 'https://private-exception.invalid/?token=private-token', ['X-Request-Id' => $requestId]);
$timeout = new ConnectException('private-timeout', $request, null, ['errno' => 28]);
$unreachable = new ConnectException('private-network', $request, null, ['errno' => 7]);
$cancelled = new CancellationException('private-cancellation');
foreach (['timeout' => $timeout, 'transport_failed' => $unreachable, 'cancelled' => $cancelled] as $code => $failure) {
    $events = [];
    verify(capture(static fn () => api([$failure], $observer)->find(173)) === $failure, 'native failure identity');
    $diagnostic = end($events);
    verify($diagnostic['stage'] === 'transport' && $diagnostic['code'] === $code && !isset($diagnostic['status']), 'transport classification');
}

$events = [];
$headerFailure = new RuntimeException('private-header-hook');
$client = api([new Response(200)], $observer, [
    'on_headers' => static function () use ($headerFailure): void { throw $headerFailure; },
]);
$failure = capture(static fn () => $client->find(173));
verify($failure instanceof RequestException && $failure->getPrevious() === $headerFailure, 'native header callback failure');
$diagnostic = end($events);
verify($diagnostic['code'] === 'response_receive_failed' && $diagnostic['status'] === 200, 'header-phase failure classification');

$events = [];
$statsFailure = new RuntimeException('private-stats-hook');
$client = api([new Response(201)], $observer, [
    'on_stats' => static function () use ($statsFailure): void { throw $statsFailure; },
]);
verify(capture(static fn () => $client->find(173)) === $statsFailure, 'native stats callback failure');
$diagnostic = end($events);
verify($diagnostic['code'] === 'response_processing_failed' && $diagnostic['status'] === 201, 'post-response failure classification');

$events = [];
$retry = Middleware::retry(
    static fn (int $attempt, $request, $response) => $attempt === 0 && $response?->getStatusCode() === 503,
    static fn () => 0,
);
$client = api([new Response(503, ['X-Response-Id' => $responseId, 'Retry-After' => '30']), $unreachable], $observer, [], [$retry]);
verify(capture(static fn () => $client->find(173)) === $unreachable, 'native retry fails with final attempt exception');
$diagnostic = end($events);
verify($diagnostic['code'] === 'transport_failed' && !isset($diagnostic['status']) &&
    !isset($diagnostic['responseId']) && !isset($diagnostic['retryAfterSeconds']), 'final failure carries current attempt metadata');
verify(array_column($events, 'code') === ['request_sent', 'response_received', 'request_sent', 'transport_failed'], 'native retry attempt phases');

foreach ($allEvents as $event) {
    verify($event['operationId'] === 'findItem.original' && $event['method'] === 'GET' && $event['path'] === '/items/{id}', 'static operation identity');
    verify(array_diff(array_keys($event), ['operationId', 'method', 'path', 'status', 'requestId', 'responseId', 'traceId', 'retryAfterSeconds', 'stage', 'code']) === [], 'diagnostic shape');
}
$serialized = json_encode($allEvents, JSON_THROW_ON_ERROR);
verify(!str_contains($serialized, 'private-') && !str_contains($serialized, 'hidden-query') && !str_contains($serialized, '/items/173'), 'private data absent');

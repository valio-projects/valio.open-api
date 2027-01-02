<?php

declare(strict_types=1);

use Fixtures\Wire\Api\WireApi;
use Fixtures\Wire\Models\Mode;
use Fixtures\Wire\Models\Selection;
use Fixtures\Wire\Models\Settings;
use GuzzleHttp\Client;
use GuzzleHttp\Handler\MockHandler;
use GuzzleHttp\HandlerStack;
use GuzzleHttp\Middleware;
use GuzzleHttp\Psr7\Response;

require $argv[1];
$generated = $argv[2];
$runtime = $generated . '/Runtime/GuzzleCallDiagnostics.php';
if (is_file($runtime)) {
    require $runtime;
}
set_error_handler(static function (int $severity, string $message): never {
    throw new ErrorException($message, 0, $severity);
}, E_DEPRECATED);
require $generated . '/Models/Selection.php';
require $generated . '/Models/Mode.php';
require $generated . '/Models/Settings.php';
require $generated . '/Api/WireApi.php';
restore_error_handler();

function verify(bool $condition, string $message): void
{
    if (!$condition) {
        throw new RuntimeException($message);
    }
}

$choice = Selection::from('on/off');
$settings = new Settings($choice, null, [0.25], trace_label: 'supplied');
verify($settings->anything === null && $settings->thresholds === [0.25], 'nullable and optional DTO properties');
verify(Mode::from(0)->value === 0 && Mode::from(2147483648)->value === 2147483648 &&
    Mode::from(PHP_INT_MIN)->value === PHP_INT_MIN, 'native enum backing matches each wire integer');

$reply = new Response(200, ['Content-Type' => 'application/octet-stream'], "\xff\0response");
$reply->getBody()->seek(2);
$queue = new MockHandler([...array_fill(0, 8, new Response(204)), $reply, new Response(204), new Response(204)]);
$handler = HandlerStack::create($queue);
$history = [];
$handler->push(Middleware::history($history));
$transport = new Client([
    'handler' => $handler,
    'base_uri' => 'https://example.invalid',
    'headers' => ['X-Default' => 'preserved']
]);
$diagnostics = [];
$client = is_file($runtime)
    ? new WireApi($transport, static function (array $metadata) use (&$diagnostics): void { $diagnostics[] = $metadata; })
    : new WireApi($transport);

$client->sendText($choice, false, 1.25, Mode::from(PHP_INT_MIN));
$client->sendText(Selection::from('standby+%? #'), true);
try {
    $client->sendText($choice, false, 0.1);
    throw new LogicException('Expected the named scalar minimum to reject before transport');
} catch (InvalidArgumentException $expected) {
    verify(count($history) === 2, 'named scalar constraints precede Guzzle');
}
$client->sendRequiredJson('value');
$client->sendRequiredJson(null);
$client->sendOptionalJson();
$client->sendOptionalJson(null);
$client->sendOptionalJson(0);
$client->sendBinary();
$payload = $generated . '/payload.bin';
file_put_contents($payload, "\0\xffrequest");
verify($client->sendBinary(new SplFileInfo($payload)) === $reply && $reply->getBody()->tell() === 2,
    'raw alternate media response preserves PSR identity and stream cursor');
$client->sendStructured($settings);
$client->byKeys(['a/b', '?#%,+ é'], [$choice, Selection::from('standby+%? #')]);

$requests = array_column($history, 'request');
verify(count($requests) === 11, 'native Guzzle observed the expected requests');
verify($requests[0]->getUri()->getPath() === '/test/on%2Foff' && $requests[0]->getUri()->getQuery() === 'filter.threshold=1.25', 'enum path escaping and numeric query wire format');
verify($requests[0]->getHeaderLine('X-Mode') === (string) PHP_INT_MIN, 'numeric enum serialized in header');
verify($requests[0]->getHeaderLine('X-Default') === 'preserved', 'client default headers retained');
verify($requests[0]->getHeaderLine('Content-Type') === 'text/plain; charset=utf-8' && (string) $requests[0]->getBody() === 'false', 'text media wire body');
verify($requests[1]->getUri()->getPath() === '/test/standby%2B%25%3F%20%23' &&
    !$requests[1]->hasHeader('X-Mode') && $requests[1]->getUri()->getQuery() === '' &&
    (string) $requests[1]->getBody() === 'true', 'optional query and header omitted');
verify($requests[2]->getHeaderLine('Content-Type') === 'application/vnd.example+json' && (string) $requests[2]->getBody() === '"value"', 'vendor JSON serializes string as JSON');
verify((string) $requests[3]->getBody() === 'null', 'required nullable JSON transmits null');
verify(!$requests[4]->hasHeader('Content-Type') && (string) $requests[4]->getBody() === '', 'optional absent JSON omits its media');
verify($requests[5]->getHeaderLine('Content-Type') === 'application/json' && (string) $requests[5]->getBody() === 'null', 'optional explicit JSON null transmitted');
verify((string) $requests[6]->getBody() === '0', 'optional JSON zero preserved');
verify(!$requests[7]->hasHeader('Content-Type') && (string) $requests[7]->getBody() === '', 'optional binary omitted');
verify($requests[8]->getHeaderLine('Content-Type') === 'application/octet-stream' &&
    (string) $requests[8]->getBody() === "\0\xffrequest", 'binary request streamed without JSON encoding');
$structured = json_decode((string) $requests[9]->getBody(), true, flags: JSON_THROW_ON_ERROR);
verify($structured['trace-label'] === 'supplied' && !array_key_exists('trace_label', $structured) &&
    $structured['selection'] === 'on/off' && $structured['thresholds'] === [0.25] &&
    array_key_exists('nullable', $structured) && $structured['nullable'] === null, 'JSON DTO preserves declared wire keys and values');
verify($requests[10]->getUri()->getPath() === '/keys/a%2Fb,%3F%23%25%2C%2B%20%C3%A9/on%2Foff,standby%2B%25%3F%20%23' &&
    $requests[10]->getUri()->getQuery() === '' && $requests[10]->getUri()->getFragment() === '',
    'simple path arrays must preserve delimiters and escape each scalar or enum value');

$queue->append(new Response(204));
$client->styledKeys('team/a', ['a,b', 'x?#%'], ['x.y', 'a/b'], ['a;b', 'x=y'], 'p/q', ['m,n', 'o']);
verify(end($history)['request']->getUri()->getPath() === '/styled/;owner-name=team%2Fa/;item-keys=a%2Cb;item-keys=x%3F%23%25/.x%2Ey.a%2Fb/;ids=a%3Bb,x%3Dy/.p%2Fq/.m%2Cn,o',
    'matrix and label delimiters must remain distinct from item data');
if (is_file($runtime)) {
    verify(end($diagnostics)['path'] === '/styled/{owner-name}/{item-keys}/{labels}/{ids}/{tag}/{groups}', 'styled arguments must not replace the path template');
}

foreach ([['HEAD', 200, ''], ['GET', 200, '0'], ['GET', 202, ''], ['GET', 204, ''], ['GET', 205, '']] as [$method, $status, $content]) {
    $result = new Response($status, ['Content-Type' => 'application/json'], $content);
    $queue->append($result);
    $diagnostics = [];
    $actual = $method === 'HEAD' ? $client->headResult() : $client->getResult();
    verify(end($history)['request']->getMethod() === $method && $actual === $result && $actual->getBody()->tell() === 0,
        'HEAD and mixed success statuses preserve the original PSR response with its untouched stream');
    if (is_file($runtime)) {
        verify(array_column($diagnostics, 'code') === ['request_sent', 'response_received'] &&
            end($diagnostics)['status'] === $status && end($diagnostics)['method'] === $method,
            'HEAD and mixed success statuses produce no body processing failure');
    }
}

if (is_file($runtime)) {
    $count = count($history);
    try {
        $client->sendRequiredJson("\xff");
        throw new LogicException('Expected the JSON writer to reject invalid bytes');
    } catch (JsonException $expected) {
        verify(count($history) === $count && end($diagnostics)['code'] === 'request_serialization_failed',
            'JSON serialization failure reported before native dispatch');
    }
}

<?php

declare(strict_types=1);

namespace __VALIO_RUNTIME_NAMESPACE__;

use GuzzleHttp\ClientInterface;
use GuzzleHttp\Exception\BadResponseException;
use GuzzleHttp\Exception\ConnectException;
use GuzzleHttp\Exception\InvalidArgumentException;
use GuzzleHttp\Exception\RequestException;
use GuzzleHttp\Promise\CancellationException;
use GuzzleHttp\Psr7\Exception\MalformedUriException;
use GuzzleHttp\RequestOptions;
use GuzzleHttp\TransferStats;
use Psr\Http\Message\MessageInterface;
use Psr\Http\Message\ResponseInterface;

/** Per-call Guzzle diagnostics. The callback receives only the entries explicitly projected here. */
final class GuzzleCallDiagnostics
{
    private const UUID = '/\A(?!00000000-0000-0000-0000-000000000000\z)[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\z/i';
    private const TRACE = '/\A(?!0{32}\z)[a-f0-9]{32}\z/i';
    private const CURL_TIMEOUT = 28;
    private const CURL_ABORTED = 42;
    private const CURL_RESPONSE_ERRORS = [8, 18, 23, 56, 61];

    private string $stage = 'request-validation';
    private bool $sent = false;
    private array $request = [];
    private array $headers = [];
    private array $response = [];
    private ?\Throwable $headersFailure = null;
    private ?\Throwable $statsFailure = null;
    private readonly array $operation;

    public function __construct(
        private readonly ?\Closure $observer,
        string $operationId,
        string $method,
        string $path,
    ) {
        $this->operation = ['operationId' => $operationId, 'method' => $method, 'path' => $path];
    }

    public function serializing(): void
    {
        $this->stage = 'request-serialization';
    }

    /** Compose handler callbacks without changing the configured handler, middleware, or HTTP error policy. */
    public function options(ClientInterface $client): array
    {
        $this->stage = 'transport';
        if ($this->observer === null) {
            return [];
        }

        try {
            $onStats = $client->getConfig(RequestOptions::ON_STATS);
            $onHeaders = $client->getConfig(RequestOptions::ON_HEADERS);
        } catch (\Throwable) {
            return [];
        }

        $options = [];
        if ($onHeaders === null || \is_callable($onHeaders)) {
            $options[RequestOptions::ON_HEADERS] = function (mixed $response) use ($onHeaders): void {
                $this->headers = $response instanceof ResponseInterface ? self::responseMetadata($response) : [];
                $this->headersFailure = null;
                try {
                    if ($onHeaders !== null) {
                        $onHeaders($response);
                    }
                } catch (\Throwable $cause) {
                    $this->headersFailure = $cause;
                    throw $cause;
                }
            };
        }
        if ($onStats === null || \is_callable($onStats)) {
            $options[RequestOptions::ON_STATS] = function (mixed $stats) use ($onStats): void {
                if ($stats instanceof TransferStats) {
                    $this->transfer($stats);
                }
                $this->statsFailure = null;
                try {
                    if ($onStats !== null) {
                        $onStats($stats);
                    }
                } catch (\Throwable $cause) {
                    $this->statsFailure = $cause;
                    throw $cause;
                }
            };
        }
        return $options;
    }

    public function receive(mixed $response): void
    {
        if ($this->observer === null) {
            return;
        }
        $this->stage = 'response-receive';
        if (!$response instanceof ResponseInterface) {
            return;
        }
        $this->sent();
        $this->received(self::responseMetadata($response));
        if (isset($this->response['status']) && ($this->response['status'] < 200 || $this->response['status'] >= 300)) {
            $this->report('http', 'http_error');
        }
    }

    /** Projects the failure while the caller rethrows the same native exception. */
    public function failure(\Throwable $cause): void
    {
        if ($this->observer === null) {
            return;
        }
        if ($this->stage === 'request-validation') {
            $this->report($this->stage, 'request_validation_failed');
            return;
        }
        if ($this->stage === 'request-serialization') {
            $this->report($this->stage, 'request_serialization_failed');
            return;
        }
        if ($this->stage === 'response-receive') {
            $this->report($this->stage, 'response_receive_failed');
            return;
        }

        try {
            $this->transportFailure($cause);
        } catch (\Throwable) {
            // A custom exception or response can fail to expose its metadata.
            $this->report('transport', 'transport_failed');
        }
    }

    private function transportFailure(\Throwable $cause): void
    {
        $errno = null;
        if ($cause instanceof RequestException || $cause instanceof ConnectException) {
            $handler = $cause->getHandlerContext();
            $errno = $handler['errno'] ?? null;
            $this->request = self::correlation($cause->getRequest(), false);
            $this->sent();
            $response = $cause instanceof RequestException ? $cause->getResponse() : null;
            if ($response !== null) {
                $this->received(self::responseMetadata($response));
            } elseif ($this->response === []) {
                $this->received($this->headers + self::handlerStatus($handler));
            }
        } elseif ($this->headers !== []) {
            $this->sent();
            $this->received($this->headers);
        }
        $previous = $cause->getPrevious();

        if ($this->headersFailure !== null && ($cause === $this->headersFailure || $previous === $this->headersFailure)) {
            $this->report('response-receive', 'response_receive_failed');
        } elseif ($this->response !== [] &&
            $this->statsFailure !== null && ($cause === $this->statsFailure || $previous === $this->statsFailure)) {
            $this->report('response-processing', 'response_processing_failed');
        } elseif ($cause instanceof CancellationException || $errno === self::CURL_ABORTED) {
            $this->report('transport', 'cancelled');
        } elseif ($errno === self::CURL_TIMEOUT) {
            $this->report('transport', 'timeout');
        } elseif ($cause instanceof BadResponseException) {
            $this->report('http', 'http_error');
        } elseif (\in_array($errno, self::CURL_RESPONSE_ERRORS, true)) {
            $this->report('response-receive', 'response_receive_failed');
        } elseif ($this->response !== []) {
            $this->report('response-processing', 'response_processing_failed');
        } elseif (!$this->sent && ($cause instanceof InvalidArgumentException || $cause instanceof MalformedUriException)) {
            $this->report('request-serialization', 'request_serialization_failed');
        } else {
            $this->report('transport', 'transport_failed');
        }
    }

    /** Transfer statistics identify the actual request after Guzzle defaults and middleware. */
    private function transfer(TransferStats $stats): void
    {
        $this->sent = false;
        $this->request = self::correlation($stats->getRequest(), false);
        $this->response = [];
        $this->sent();
        $response = $stats->getResponse();
        $this->received($response !== null
            ? self::responseMetadata($response)
            : $this->headers + self::handlerStatus($stats->getHandlerStats()));
        $this->headers = [];
    }

    private function sent(): void
    {
        if (!$this->sent) {
            $this->sent = true;
            $this->report('transport', 'request_sent');
        }
    }

    private function received(array $metadata): void
    {
        if ($metadata !== [] && $metadata !== $this->response) {
            $this->response = $metadata;
            $this->report('response-receive', 'response_received');
        }
    }

    private function report(string $stage, string $code): void
    {
        try {
            ($this->observer)(\array_replace($this->operation, $this->request, $this->response, [
                'stage' => $stage,
                'code' => $code,
            ]));
        } catch (\Throwable) {
            // Observer failures have no effect on the Guzzle operation.
        }
    }

    private static function responseMetadata(ResponseInterface $response): array
    {
        $metadata = self::correlation($response, true);
        try {
            $status = $response->getStatusCode();
            if (\is_int($status) && $status >= 100 && $status <= 599) {
                $metadata['status'] = $status;
            }
        } catch (\Throwable) {
            // Metadata access must not affect returning the native response.
        }

        $seconds = self::retryAfter($response);
        if ($seconds !== null) {
            $metadata['retryAfterSeconds'] = $seconds;
        }
        return $metadata;
    }

    private static function handlerStatus(array $handler): array
    {
        $status = $handler['http_code'] ?? null;
        return \is_int($status) && $status >= 100 && $status <= 599 ? ['status' => $status] : [];
    }

    private static function retryAfter(ResponseInterface $response): ?int
    {
        $retryAfter = self::header($response, 'Retry-After');
        if ($retryAfter !== null && \preg_match('/\A[0-9]+\z/', $retryAfter)) {
            $digits = \ltrim($retryAfter, '0');
            $maximum = (string) \min(\PHP_INT_MAX, 9007199254740991);
            if (\strlen($digits) < \strlen($maximum)
                || (\strlen($digits) === \strlen($maximum) && \strcmp($digits, $maximum) <= 0)) {
                return (int) $digits;
            }
            return null;
        }
        $target = self::httpDate($retryAfter);
        return $target === null ? null : \max(0, $target - (self::httpDate(self::header($response, 'Date')) ?? \time()));
    }

    private static function correlation(MessageInterface $message, bool $isResponse): array
    {
        $result = [];
        $requestId = self::header($message, 'X-Request-Id');
        if ($requestId !== null && \preg_match(self::UUID, $requestId)) {
            $result['requestId'] = $requestId;
        }
        $responseId = $isResponse ? self::header($message, 'X-Response-Id') : null;
        if ($responseId !== null && \preg_match(self::UUID, $responseId)) {
            $result['responseId'] = $responseId;
        }
        $traceId = self::header($message, 'X-Trace-Id');
        if ($traceId === null) {
            $traceparent = self::header($message, 'traceparent');
            if ($traceparent !== null && \preg_match('/\A(?!ff)[a-f0-9]{2}-([a-f0-9]{32})-(?!0{16})[a-f0-9]{16}-[a-f0-9]{2}\z/i', $traceparent, $parts)) {
                $traceId = $parts[1];
            }
        }
        if ($traceId !== null && \preg_match(self::TRACE, $traceId)) {
            $result['traceId'] = $traceId;
        }
        return $result;
    }

    private static function header(MessageInterface $message, string $name): ?string
    {
        try {
            $values = $message->getHeader($name);
            $value = $values[0] ?? null;
            return \count($values) === 1 && \is_string($value) ? $value : null;
        } catch (\Throwable) {
            return null;
        }
    }

    private static function httpDate(?string $value): ?int
    {
        if ($value === null || !\preg_match('/\A[A-Za-z]{3}, [0-9]{2} [A-Za-z]{3} [0-9]{4} [0-9]{2}:[0-9]{2}:[0-9]{2} GMT\z/', $value)) {
            return null;
        }
        $format = 'D, d M Y H:i:s \G\M\T';
        $date = \DateTimeImmutable::createFromFormat('!' . $format, $value, new \DateTimeZone('UTC'));
        return $date !== false && $date->format($format) === $value ? $date->getTimestamp() : null;
    }
}

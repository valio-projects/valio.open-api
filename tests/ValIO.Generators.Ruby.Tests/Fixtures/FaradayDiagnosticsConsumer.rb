# frozen_string_literal: true

require 'net/http'
require_relative 'generated/api/items_service'
require_relative 'generated/models/state'
require_relative 'generated/models/label'
require_relative 'generated/models/summary'

PATH_VALUE = 'private-item'
QUERY_VALUE = 'private-query'
PAYLOAD = { confidential: 'private-request-body' }.freeze
REQUEST_ID = '12345678-1234-1234-1234-123456789abc'
RESPONSE_ID = '87654321-4321-4321-4321-cba987654321'
TRACE_ID = '0123456789abcdef0123456789abcdef'

def assert(condition, message)
  raise message unless condition
end

def assert_raises(expected)
  yield
  raise "Expected #{expected}"
rescue expected => error
  error
end

def call(service, payload = PAYLOAD)
  service.update_item(PATH_VALUE, payload, view: QUERY_VALUE)
end

def check_events(events, *codes)
  assert(events.map { |event| event[:code] } == codes, "Unexpected event codes: #{events.map { |event| event[:code] }}")
  events.each do |event|
    assert(event.frozen? && event.values.grep(String).all?(&:frozen?), 'Diagnostic metadata must be immutable')
    assert(event.values_at(:operationId, :method, :path) == ['update_item', 'POST', '/items/{item-id}'], 'Operation metadata was incorrect')
    assert(event.keys.all? { |key| %i[operationId method path stage code status requestId responseId traceId retryAfterSeconds].include?(key) },
           'A field outside the safe metadata projection was exposed')
    assert(event.values.grep(String).none? { |value| value.include?('private-') }, 'Sensitive value leaked into diagnostics')
  end
end

def service(observer, middleware: nil, &reply)
  stubs = Faraday::Adapter::Test::Stubs.new { |stub| stub.post("/items/#{PATH_VALUE}", &reply) }
  connection = Faraday.new(url: 'https://private-host.invalid', headers: {
    'X-Request-ID' => REQUEST_ID, 'Authorization' => 'Bearer private-token',
    'traceparent' => "00-#{TRACE_ID}-123456789abcdef0-01"
  }) do |builder|
    builder.response middleware if middleware.is_a?(Symbol)
    builder.use middleware if middleware.is_a?(Class)
    builder.adapter :test, stubs
  end
  ItemsService.new(connection, on_valio_diagnostic: observer)
end

events = []
client = service(events.method(:<<)) do |env|
  assert(URI.decode_www_form(env.url.query).to_h['view'] == QUERY_VALUE, 'The original query was changed')
  assert(JSON.parse(env.body)['confidential'] == PAYLOAD[:confidential], 'The original request body was changed')
  [201, { 'x-response-id' => RESPONSE_ID, 'X-Request-ID' => 'private-service-credential',
          'Authorization' => 'private-response-token', 'Retry-After' => '4' }, 'private-response-body']
end
assert(call(client) == 'private-response-body', 'The regular raw response body was changed')
check_events(events, 'request_sent', 'response_received')
assert(events.first.values_at(:stage, :requestId, :traceId) == ['transport', REQUEST_ID, TRACE_ID], 'Request metadata was incorrect')
assert(events.last.values_at(:stage, :status, :requestId, :responseId, :traceId, :retryAfterSeconds) ==
       ['response-receive', 201, REQUEST_ID, RESPONSE_ID, TRACE_ID, 4], 'Response metadata was incorrect')

events.clear
assert_raises(ArgumentError) { client.update_item(nil, PAYLOAD, view: QUERY_VALUE) }
check_events(events, 'request_validation_failed')
assert(events.first[:stage] == 'request-validation', 'Wrong validation stage')

events.clear
bad_body = Object.new
def bad_body.to_json(*)
  raise JSON::GeneratorError, 'private-serialization-error'
end
assert_raises(JSON::GeneratorError) { call(client, bad_body) }
check_events(events, 'request_serialization_failed')
assert(events.first[:stage] == 'request-serialization', 'Wrong serialization stage')

events.clear
client = service(events.method(:<<)) { [404, { 'X-Response-ID' => 'private-invalid-id' }, 'private-not-found'] }
assert(call(client) == 'private-not-found', 'Ordinary non-2xx body must remain available')
check_events(events, 'request_sent', 'response_received', 'http_error')
assert(events.last[:status] == 404 && !events.last.key?(:responseId), 'The non-2xx status or ID filtering was incorrect')

events.clear
client = service(events.method(:<<), middleware: :raise_error) do
  [429, { 'X-Response-ID' => RESPONSE_ID, 'Date' => 'Wed, 21 Oct 2015 07:28:00 GMT',
          'Retry-After' => 'Wed, 21 Oct 2015 07:28:03 GMT' }, 'private-rate-limit']
end
assert_raises(Faraday::ClientError) { call(client) }
check_events(events, 'request_sent', 'response_received', 'http_error')
assert(events.last.values_at(:status, :responseId, :retryAfterSeconds) == [429, RESPONSE_ID, 3], 'The native HTTP error lacked metadata')

events.clear
client = service(events.method(:<<), middleware: :json) do
  [200, { 'content-type' => 'application/json', 'X-Response-ID' => RESPONSE_ID }, 'private-malformed-json']
end
assert_raises(Faraday::ParsingError) { call(client) }
if events.last.key?(:status)
  check_events(events, 'request_sent', 'response_received', 'invalid_json')
  assert(events.last.values_at(:status, :responseId) == [200, RESPONSE_ID], 'The JSON error lacked available response metadata')
else
  check_events(events, 'request_sent', 'invalid_json')
end

{
  Faraday::TimeoutError => 'timeout',
  Interrupt => 'cancelled',
  Faraday::ConnectionFailed => 'transport_failed',
  Net::HTTPBadResponse => 'response_receive_failed'
}.each do |native_error, code|
  events.clear
  original = native_error.new('private-native-error')
  client = service(events.method(:<<)) { raise original }
  assert(assert_raises(native_error) { call(client) }.equal?(original), 'The native exception instance was replaced')
  check_events(events, 'request_sent', code)
  assert(!events.last.key?(:status), 'A status was invented for a transport error')
end

class FailingBodyMiddleware < Faraday::Middleware
  def call(env)
    response = @app.call(env)
    def response.body
      raise IOError, 'private-body-reader-error'
    end
    response
  end
end

events.clear
client = service(events.method(:<<), middleware: FailingBodyMiddleware) { [200, {}, 'private-response'] }
assert_raises(IOError) { call(client) }
check_events(events, 'request_sent', 'response_received', 'response_processing_failed')
assert(events.last[:status] == 200, 'Response processing lost the observed status')

client = service(->(_event) { raise 'private-observer-error' }) { [200, {}, 'private-still-returned'] }
assert(call(client) == 'private-still-returned', 'An observer altered the native return value')
assert_raises(ArgumentError) { client.update_item(nil, PAYLOAD, view: QUERY_VALUE) }

# Exercise the exact request seen by Faraday, including the distinction between no body and JSON null.
wire = []
adapter = Faraday::Adapter::Test::Stubs.new do |stub|
  %w[state flag label count maybe-count raw].each do |route|
    stub.post("/#{route}") do |env|
      wire << [env.url.path, env.request_headers['Content-Type'], env.body]
      [200, {}, "reply\x00\xff".b]
    end
  end
end
connection = Faraday.new(url: 'https://test.invalid') { |builder| builder.adapter :test, adapter }
body_events = []
client = ItemsService.new(connection, on_valio_diagnostic: body_events.method(:<<))
client.set_state(State::VALUE_0)
client.set_flag
client.set_flag(false)
client.set_label(Label::READY)
client.set_count(nil)
client.maybe_count
client.maybe_count(nil)
client.maybe_count(0)
raw = "\x00\xffprivate-raw".b
assert(client.set_raw(raw) == "reply\x00\xff".b, 'The binary reply was changed')
assert(wire == [
  ['/state', 'application/vnd.valio+json; charset=UTF-8', '0'],
  ['/flag', nil, ''],
  ['/flag', 'application/json', 'false'],
  ['/label', 'text/plain; charset=utf-8', 'ready'],
  ['/count', 'application/json', 'null'],
  ['/maybe-count', nil, ''],
  ['/maybe-count', 'application/json', 'null'],
  ['/maybe-count', 'application/json', '0'],
  ['/raw', 'application/octet-stream', raw]
], 'Faraday received an incorrect representation, value or presence marker')
assert(body_events.map { |event| event[:code] } == %w[request_sent response_received] * wire.length, 'Incorrect body events')
assert(!body_events.inspect.include?('private-raw'), 'Binary body leaked into diagnostics')

summary = Summary.new(active: false, items: [0, nil], display_name: 'private-label', item_count: nil)
assert(JSON.parse(JSON.generate(summary)) == {
  'active' => false, 'items' => [0, nil], 'display-name' => 'private-label', 'itemCount' => nil
}, 'The model must use original property names and omit only absent keys')
summary.extra_text = 'private-note'
adapter.post(%r{\A/wire/}) do |env|
  assert(env.url.path == '/wire/a%2Fb%20%3F%23%25%2B%C3%A9', 'Path values must be encoded as individual segments')
  assert(URI.decode_www_form(env.url.query).to_h == {
    'filter.by' => 'private-value + &', 'class' => 'private-keyword'
  }, 'Faraday must receive original query names and unescaped values')
  assert(env.request_headers['X-Mode'] == '0', 'The scalar header lost its name or zero value')
  assert(env.request_headers['X-Request-Id'] == REQUEST_ID, 'The call did not override the connection header')
  assert(JSON.parse(env.body)['extra.text'] == 'private-note', 'A property assigned after initialization was omitted')
  [200, {}, 'wire-ok']
end
body_events.clear
assert_raises(ArgumentError) { client.send_wire('x', summary, filter_by: 'private-value') }
assert(body_events.last[:code] == 'request_validation_failed', 'Missing required header was accepted')
connection.headers['X-Request-Id'] = RESPONSE_ID
reply = client.send_wire('a/b ?#%+é', summary, filter_by: 'private-value + &', class_: 'private-keyword',
                         x_mode: State::VALUE_0, x_request_id: REQUEST_ID)
assert(reply == 'wire-ok', 'Faraday result was changed')
assert(body_events[-2].values_at(:path, :requestId) == ['/wire/{item-id}', REQUEST_ID], 'Wrong request metadata')
assert(!body_events.inspect.include?('private-'), 'Wire values leaked into diagnostics')

adapter.get(%r{\A/keys/}) do |env|
  assert(env.url.path == '/keys/a%2Fb,%3F%23%25%2C%2B%20%C3%A9/0,7' && env.url.query.nil? && env.url.fragment.nil?,
         'Simple path arrays must preserve delimiters and escape each scalar or enum value')
  [200, {}, 'keys-ok']
end
assert(client.by_keys(['a/b', '?#%,+ é'], [State::VALUE_0, State::VALUE_7]) == 'keys-ok', 'Array path result was changed')
assert(body_events.last[:path] == '/keys/{item-keys}/{states}', 'Array values replaced the diagnostic template')

adapter.get(%r{\A/styled/}) do |env|
  assert(env.url.path == '/styled/;owner-name=team%2Fa/;item-keys=a%2Cb;item-keys=x%3F%23%25/.x%2Ey.a%2Fb/;ids=a%3Bb,x%3Dy/.p%2Fq/.m%2Cn,o',
         'Matrix or label path delimiters were lost')
  assert(URI.decode_www_form(env.url.query).to_h == { 'req' => 'input', 'response' => 'output' },
         'Faraday locals shadowed public query keywords')
  [204, {}, '']
end
client.styled_keys('team/a', ['a,b', 'x?#%'], ['x.y', 'a/b'], ['a;b', 'x=y'], 'p/q', ['m,n', 'o'],
                   req: 'input', response: 'output')
assert(body_events.last[:path] == '/styled/{owner-name}/{item-keys}/{labels}/{ids}/{tag}/{groups}', 'Styled arguments replaced the diagnostic template')

adapter.head('/result') { [200, { 'Content-Type' => 'application/json' }, ''] }
replies = [[200, '0'], [202, ''], [204, ''], [205, '']]
adapter.get('/result') do
  status, body = replies.shift
  [status, { 'Content-Type' => 'application/json' }, body]
end
[['HEAD', 200, ''], ['GET', 200, '0'], ['GET', 202, ''], ['GET', 204, ''], ['GET', 205, '']].each do |method, status, expected|
  body_events.clear
  actual = method == 'HEAD' ? client.head_result : client.get_result
  assert(actual == expected, 'Faraday response body changed for HEAD or mixed success status')
  assert(body_events.map { |event| event[:code] } == %w[request_sent response_received] &&
         body_events.last.values_at(:status, :method) == [status, method], 'Invalid HEAD or mixed success diagnostics')
end

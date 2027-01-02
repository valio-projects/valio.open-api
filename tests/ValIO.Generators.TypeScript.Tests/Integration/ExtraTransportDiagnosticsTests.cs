using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises opt-in diagnostics on native clients and both Angular subscription styles.</summary>
[TestFixture]
[NonParallelizable]
public sealed class ExtraTransportDiagnosticsTests
{
    /// <summary>Native and Angular transports sharing the separate final call options argument.</summary>
    private static readonly string[] Transports = ["got", "ky", "ofetch", "undici", "angular-promise", "angular-rxjs"];

    /// <summary>Ensures selecting native clients alone never changes their public signatures or dependencies.</summary>
    /// <returns>The asynchronous generation check.</returns>
    [Test]
    public async Task DefaultClientsOmitDiagnosticBindings()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = [.. Transports] });
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath == "runtime/call-diagnostics.ts" ||
            file.Content.Contains("ValioCall", StringComparison.Ordinal));
    }

    /// <summary>Checks request preparation, dispatch, status, decoding and validation against native response shapes.</summary>
    /// <returns>The strict compilation and runtime assertions for all transport variants.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task DiagnosticsPreserveNativeCallsAndStatusResults()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [.. Transports], TransportDiagnostics = true, DetailedValidation = true
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "Native call diagnostics", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const { ValioCallError } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const { firstValueFrom, of, throwError } = require('rxjs');
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function (name, ...args) {
              if (['ky', 'got', 'undici', 'ofetch'].includes(name)) return {};
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpHeaders: class extends Headers {
                set(key, value) { super.set(key, value); return this; }
              }};
              return load.call(this, name, ...args);
            };
            const api = path.join(root, 'api');
            const { UploadsService } = require(path.join(api, 'uploadsService.service.js'));
            const { UploadsPromiseService } = require(path.join(api, 'uploadsPromiseService.service.js'));
            const secret = 'private-body';
            const nativeError = new Error(secret);
            (async () => {
              for (const transport of {{{JsonSerializer.Serialize(Transports)}}}) {
                const events = [];
                const observer = { onValioDiagnostic(event) {
                  events.push(event);
                  throw new Error('an observer cannot replace the response');
                }};
                let status, data, failure, calls = 0;
                const native = (url, options) => {
                  calls++;
                  assert.equal('onValioDiagnostic' in options, false);
                  assert.equal('callOptions' in options, false);
                  if (transport === 'ky') assert.equal(options.retry, 0);
                  const headers = new Headers({ 'Content-Type': 'application/json', 'Retry-After': '11', 'Set-Cookie': secret });
                  const json = async () => {
                    assert.notEqual(status, 204);
                    if (data instanceof Error) throw data;
                    return data;
                  };
                  if (transport.startsWith('angular-')) {
                    assert.equal(options.observe, 'response');
                    return failure ? throwError(() => failure) : of({ status, headers, body: data });
                  }
                  if (failure) return Promise.reject(failure);
                  if (transport === 'ky') return { status, headers, json };
                  if (transport === 'ofetch') return { status, headers, _data: data };
                  return { statusCode: status, headers: Object.fromEntries(headers), body: transport === 'got' ? data : { json } };
                };
                const http = { post: (url, body, options) => native(url, options) };
                const invoke = (name = 'mixed', params = { body: secret }) => {
                  events.length = 0;
                  if (transport === 'angular-rxjs') return firstValueFrom(new UploadsService(http)[name](params, observer));
                  if (transport === 'angular-promise') return new UploadsPromiseService(http)[name](params, undefined, observer);
                  const fn = require(path.join(api, name, name + '.' + transport + '.js'))[name];
                  if (transport === 'ky') return fn(params, { retry: 0 }, undefined, { post: native }, observer);
                  return fn(params, undefined, transport === 'ofetch' ? { raw: native } : native, observer);
                };
                const rejects = (code, cause) => error => {
                  assert.ok(error instanceof ValioCallError, transport);
                  assert.equal(error.diagnostic.code, code, transport);
                  assert.equal(error.diagnostic, events.at(-1));
                  if (cause) assert.equal(error.cause, cause);
                  assert.equal(JSON.stringify([events, error]).includes(secret), false);
                  return true;
                };
                await assert.rejects(invoke('mixed', { body: 42 }), rejects('request_validation_failed'));
                const formData = globalThis.FormData;
                try {
                  globalThis.FormData = class { constructor() { throw nativeError; } };
                  await assert.rejects(invoke('uploadOptional', {}), rejects('request_serialization_failed', nativeError));
                } finally {
                  globalThis.FormData = formData;
                }
                assert.equal(calls, 0);
                status = 200;
                data = secret;
                assert.deepEqual(await invoke(), { status, body: data, isSuccessful: true, isFailed: false });
                assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received']);
                assert.equal(events.at(-1).operationId, 'mixed');
                assert.equal(events.at(-1).path, '/mixed');
                assert.equal(events.at(-1).status, 200);
                assert.equal(JSON.stringify(events).includes(secret), false);
                data = 42;
                await assert.rejects(invoke(), rejects('response_validation_failed'));
                assert.equal(events.at(-1).status, 200);
                if (transport === 'ky' || transport === 'undici') {
                  data = new SyntaxError(secret);
                  await assert.rejects(invoke(), rejects('invalid_json', data));
                }
                status = 404;
                data = { reason: secret };
                assert.deepEqual(await invoke(), { status, body: data, isSuccessful: false, isFailed: true });
                assert.equal(events.at(-1).code, 'http_error');
                assert.equal(events.at(-1).retryAfterSeconds, 11);
                status = 204;
                data = null;
                assert.equal((await invoke()).body, undefined);
                assert.equal(await invoke('uploadOptional', {}), transport === 'angular-rxjs' ? null : undefined);
                assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received']);
                assert.equal(events.at(-1).status, 204);
                const requestId = '78d459e0-1269-40cf-b520-d31c21b13178';
                await invoke('upload', { form: {}, headers: { X_Request_ID: requestId } });
                assert.equal(events[0].requestId, requestId, transport);
                failure = nativeError;
                await assert.rejects(invoke(), rejects('transport_failed', nativeError));
              }
              console.log('native call diagnostics passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "rxjs");
        output.Should().Contain("native call diagnostics passed");
    }

    /// <summary>Compiles DTO and primitive operations without schemas and checks unvalidated status and abort handling.</summary>
    /// <returns>The strict TypeScript consumer check and execution against local native client doubles.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task DiagnosticsWithoutValidatorsPreserveHeadersResultsAndCancellation()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScriptCompile/compile-contracts-3.1.json");
        var primitive = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        document.Paths!.Add("/mixed", primitive.Paths!["/mixed"]);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [.. Transports], TransportDiagnostics = true
        });
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith(".schema.ts", StringComparison.Ordinal));
        var sources = context.GeneratedFiles.ToList();
        sources.Add(new GeneratedFile("consumer.ts", """
            import type { Observable } from 'rxjs';
            import type { Envelope, GetItemResults, ItemsService, ItemsPromiseService, UploadsService,
                          UploadsPromiseService, MixedResults, ValioCallOptions } from './index';
            import { getItem as got } from './api/getItem/getItem.got';
            import { getItem as ky } from './api/getItem/getItem.ky';
            import { getItem as ofetch } from './api/getItem/getItem.ofetch';
            import { getItem as undici } from './api/getItem/getItem.undici';
            declare const items: ItemsService, itemPromises: ItemsPromiseService;
            declare const uploads: UploadsService, uploadPromises: UploadsPromiseService;
            const options: ValioCallOptions = { onValioDiagnostic(event) { void event.status; } };
            const minimal = { route: { id: 'item' } };
            const full = { ...minimal, headers: { X_Request_ID: 'request' }, query: { tags: ['a'] } };
            const calls: Promise<GetItemResults>[] = [
              got(minimal), ky(minimal), ofetch(minimal), undici(minimal), itemPromises.getItem(minimal),
              got(full, undefined, undefined, options), ky(full, { retry: 0 }, undefined, undefined, options),
              ofetch(full, undefined, undefined, options), undici(full, undefined, undefined, options),
              itemPromises.getItem(full, undefined, options)
            ];
            const dto: Observable<Envelope | null> = items.getItem(full, options);
            const primitive: Observable<string | undefined | null> = uploads.mixed({ body: 'input' });
            const status: Promise<MixedResults> = uploadPromises.mixed({ body: 'input' }, undefined, options);
            """));
        await GeneratedTypeScriptCompiler.Compile(sources, "Unvalidated native diagnostics", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const { firstValueFrom, of, throwError } = require('rxjs');
            const { ValioCallError } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function (name, ...args) {
              if (['ky', 'got', 'undici', 'ofetch'].includes(name)) return {};
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpHeaders: class extends Headers {
                set(key, value) { super.set(key, value); return this; }
              }, HttpParams: class extends URLSearchParams {
                set(key, value) { super.set(key, value); return this; }
              } };
              return load.call(this, name, ...args);
            };
            const api = path.join(root, 'api');
            const { ItemsService } = require(path.join(api, 'itemsService.service.js'));
            const { ItemsPromiseService } = require(path.join(api, 'itemsPromiseService.service.js'));
            const params = { route: { id: 'hidden/id' } };
            const requestId = '78d459e0-1269-40cf-b520-d31c21b13178';
            const responseId = 'fcd65422-6e45-48ea-912b-4ab379ebae71';
            (async () => {
              for (const transport of {{{JsonSerializer.Serialize(Transports)}}}) {
                const events = [];
                const callOptions = { onValioDiagnostic: event => events.push(event) };
                let status = 200;
                const send = (url, options) => {
                  const wire = new URL(url, 'https://example.test');
                  assert.equal(wire.pathname, '/items/hidden%2Fid');
                  if (status === 404 && !options.signal?.aborted) assert.equal(wire.searchParams.get('state'), 'draft');
                  assert.equal('onValioDiagnostic' in options, false);
                  assert.equal('onResponseParseError' in options, false);
                  const headers = new Headers({ 'X-Response-ID': responseId, 'Retry-After': '37' });
                  const body = status === 200 ? { id: 'unchecked' } : { message: 'missing' };
                  if (transport.startsWith('angular-'))
                    return status === 200 ? of({ status, headers, body }) : throwError(() => ({ status, headers, error: body }));
                  if (options.signal?.aborted) throw options.signal.reason;
                  if (transport === 'ky') return { status, headers, json: async () => body };
                  if (transport === 'ofetch') return { status, headers, _data: body };
                  return { statusCode: status, headers: Object.fromEntries(headers), body: transport === 'got' ? body : { json: async () => body } };
                };
                const invoke = (args, signal) => {
                  events.length = 0;
                  if (transport === 'angular-rxjs') return firstValueFrom(new ItemsService({ get: send }).getItem(args, callOptions));
                  if (transport === 'angular-promise') return new ItemsPromiseService({ get: send }).getItem(args, signal, callOptions);
                  const { getItem } = require(path.join(api, 'getItem', 'getItem.' + transport + '.js'));
                  if (transport === 'ky') return getItem(args, { signal, ...callOptions, onResponseParseError() {} }, undefined, { get: send }, callOptions);
                  return getItem(args, signal, transport === 'ofetch' ? { raw: send } : send, callOptions);
                };
                const success = await invoke(params);
                assert.deepEqual(transport === 'angular-rxjs' ? success : success.body, { id: 'unchecked' });
                assert.equal(events[0].requestId, undefined);
                assert.equal(events[1].responseId, responseId);
                status = 404;
                const missing = invoke({ ...params, query: { state: 'draft' }, headers: { X_Request_ID: requestId } });
                if (transport.startsWith('angular-')) await assert.rejects(missing, error =>
                   error instanceof ValioCallError && error.cause.status === 404 && error.diagnostic === events.at(-1));
                else assert.deepEqual(await missing, { status, body: { message: 'missing' }, isSuccessful: false, isFailed: true });
                assert.deepEqual(events.map(event => event.code), ['request_sent', 'response_received', 'http_error']);
                assert.equal(events[0].requestId, requestId);
                assert.equal(events[2].status, status);
                assert.equal(events[2].retryAfterSeconds, 37);
                assert.equal(events[2].path, '/items/{id}');
                if (transport === 'angular-rxjs') continue;
                const controller = new AbortController();
                controller.abort(new Error('caller reason'));
                await assert.rejects(invoke(params, controller.signal), error =>
                   error instanceof ValioCallError && error.cause === controller.signal.reason);
                assert.equal(events.at(-1).code, 'cancelled', transport);
              }
              console.log('unvalidated diagnostic clients passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "rxjs");
        output.Should().Contain("unvalidated diagnostic clients passed");
    }

    /// <summary>Checks cold RxJS subscriptions, direct body projection and cancellation teardown.</summary>
    /// <returns>The asynchronous compiler and RxJS execution checks.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task AngularSubscriptionsOwnTheirDiagnosticContext()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/runtime-contracts-3.0.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["angular-rxjs", "angular-promise"], TransportDiagnostics = true
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "Angular body diagnostics", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { firstValueFrom, Observable } = require('rxjs');
            const { ValioCallError } = require(path.join(root, 'runtime/call-diagnostics.js'));
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function (name, ...args) {
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return {};
              return load.call(this, name, ...args);
            };
            const { UploadsService } = require(path.join(root, 'api', 'uploadsService.service.js'));
            const { UploadsPromiseService } = require(path.join(root, 'api', 'uploadsPromiseService.service.js'));
            const events = [];
            const observer = { onValioDiagnostic: event => events.push(event) };
            const subscribers = [];
            let teardowns = 0;
            const http = { post: () => new Observable(subscriber => {
              subscribers.push(subscriber);
              return () => teardowns++;
            }) };
            (async () => {
              const stream = new UploadsService(http).mixed({ body: 'input' }, observer);
              assert.equal(events.length, 0);
              const first = firstValueFrom(stream);
              const second = firstValueFrom(stream);
              assert.equal(subscribers.length, 2);
              subscribers[1].next({ status: 202, body: 'second', headers: new Headers({ 'Retry-After': '11' }) });
              subscribers[0].next({ status: 200, body: 'first', headers: new Headers() });
              assert.equal(await second, 'second');
              assert.equal(await first, 'first');
              assert.deepEqual(events.map(event => event.status), [undefined, undefined, 202, 200]);
              assert.equal(events.at(-1).retryAfterSeconds, undefined);
              assert.equal(teardowns, 2);
              const controller = new AbortController();
              const service = new UploadsPromiseService(http);
              const pending = service.mixed({ body: 'input' }, controller.signal, observer);
              controller.abort(new Error('caller reason'));
              const cancelled = error => error instanceof ValioCallError && error.cause === controller.signal.reason
                && error.diagnostic.code === 'cancelled';
              await assert.rejects(pending, cancelled);
              assert.equal(teardowns, 3);
              await assert.rejects(service.mixed({ body: 'input' }, controller.signal, observer), cancelled);
              assert.equal(subscribers.length, 3);
              console.log('Angular subscription diagnostics passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "rxjs");
        output.Should().Contain("Angular subscription diagnostics passed");
    }
}

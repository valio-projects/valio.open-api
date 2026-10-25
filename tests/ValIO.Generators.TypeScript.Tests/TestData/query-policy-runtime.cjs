const http = require('node:http');
// QueryObserver intervals use browser scheduling; no DOM renderer is needed.
global.window = { addEventListener() {}, removeEventListener() {} };
const { QueryClient, QueryObserver, InfiniteQueryObserver } = require('@tanstack/react-query');
const graph = require(path.join(root, 'api/queryGraph/queryGraph.query.js'));
const scopedGraph = require(path.join(root, 'api/queryScopedGraph/queryScopedGraph.query.js'));
const bodyPresence = require(path.join(root, 'api/queryBodyPresence/queryBodyPresence.query.js'));
const credentials = require(path.join(root, 'api/listCredentials/listCredentials.query.js'));
const projects = require(path.join(root, 'api/listProjects/listProjects.query.js'));
const secret = 'upstream-value-that-must-not-enter-query-state';
const observed = [];
let graphRequests = 0;
let slowClosed = false;

async function waitUntil(condition) {
  const deadline = Date.now() + 3000;
  while (!condition()) {
    if (Date.now() >= deadline) throw new Error('generated query fixture deadline');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

async function main() {
  const server = http.createServer((request, response) => {
    const url = new URL(request.url, 'http://127.0.0.1');
    observed.push({ method: request.method, path: url.pathname, after: url.searchParams.get('afterId'),
      filter: url.searchParams.get('filter'), profile: url.searchParams.get('profile') });
    const reply = (body, status = 200) => {
      response.writeHead(status, { 'content-type': 'application/json' });
      response.end(JSON.stringify(body));
    };
    if (url.pathname === '/body-presence/query') {
      let body = '';
      request.on('data', part => { body += part; });
      request.on('end', () => reply({ query: body.length === 0 ? 'omitted' : body, profile: 'presence' }));
    } else if (url.pathname === '/graph/query' || /^\/graph\/[^/]+\/query$/.test(url.pathname)) {
      graphRequests++;
      let body = '';
      request.on('data', part => { body += part; });
      request.on('end', () => {
        const input = JSON.parse(body);
        const scoped = url.pathname === '/graph/query' ? input : { ...input, query: input.query + ':' + decodeURIComponent(url.pathname.split('/')[2]) };
        reply(input.query === 'failure' ? { message: secret } : scoped, input.query === 'failure' ? 500 : 200);
      });
    } else if (url.pathname === '/credentials') {
      const filter = url.searchParams.get('filter');
      if (filter === 'slow') {
        const timer = setTimeout(() => reply({ items: ['too late'], vaultConfigured: true }), 2000);
        request.on('close', () => { clearTimeout(timer); slowClosed = true; });
      } else if (filter === 'cycle') {
        const cursor = url.searchParams.get('afterId');
        reply({ items: [cursor || 'first'], nextAfterId: cursor === 'A' ? 'B' : 'A', vaultConfigured: true });
      } else if (filter === 'forbidden') reply({ message: secret }, 403);
      else if (filter === 'invalid') reply({ items: secret, vaultConfigured: true });
      else if (!url.searchParams.has('afterId')) reply({ items: [filter + ':first'], nextAfterId: 'cursor/+?#%', vaultConfigured: true });
      else reply({ items: [filter + ':second'], nextAfterId: null, vaultConfigured: true });
    } else if (url.pathname === '/workspaces/workspace/projects') {
      reply({ items: [url.searchParams.has('afterId') ? 'second' : 'first'],
        paging: { nextCursor: url.searchParams.has('afterId') ? null : 'project/cursor ?#%', hasMore: !url.searchParams.has('afterId') } });
    } else reply({ message: 'not found' }, 404);
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const agent = new http.Agent({ keepAlive: false });
  const request = { baseURL: 'http://127.0.0.1:' + server.address().port, proxy: false, httpAgent: agent };
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: Infinity } } });
  let unsubscribe;
  try {
    const input = { body: { query: 'alpha', profile: 'p1' } };
    const options = graph.getQueryGraphQueryOptions(input, { request, query: { staleTime: Infinity } });
    assert.equal((await client.fetchQuery(options)).body.query, 'alpha');
    assert.equal((await client.fetchQuery(options)).body.query, 'alpha');
    assert.equal(graphRequests, 1, 'same read-only POST must use query cache');
    const other = graph.getQueryGraphQueryOptions({ body: { query: 'beta', profile: 'p1' } }, { request });
    assert.notDeepEqual(options.queryKey, other.queryKey, 'POST body must participate in cache identity');
    assert.equal((await client.fetchQuery(other)).body.query, 'beta');
    await client.invalidateQueries({ queryKey: options.queryKey, refetchType: 'none' });
    await client.fetchQuery(options);
    const beforePolling = graphRequests;
    const observer = new QueryObserver(client, graph.getQueryGraphQueryOptions(input, {
      request, query: { staleTime: Infinity, refetchInterval: 25, refetchIntervalInBackground: true }
    }));
    unsubscribe = observer.subscribe(() => {});
    await waitUntil(() => graphRequests > beforePolling);
    unsubscribe(); unsubscribe = undefined;
    assert.equal(client.getMutationCache().getAll().length, 0, 'read-only operation must never create mutation state');
    const scopedA = scopedGraph.getQueryScopedGraphQueryOptions({ route: { project_id: 'project A' }, body: { query: 'scope', profile: 'p1' } }, { request, query: { staleTime: Infinity } });
    const scopedB = scopedGraph.getQueryScopedGraphQueryOptions({ route: { project_id: 'project B' }, body: { query: 'scope', profile: 'p1' } }, { request, query: { staleTime: Infinity } });
    assert.notDeepEqual(scopedA.queryKey, scopedB.queryKey, 'sanitized wire route identifiers must retain project scope');
    assert.equal((await client.fetchQuery(scopedA)).body.query, 'scope:project A');
    assert.equal((await client.fetchQuery(scopedB)).body.query, 'scope:project B');
    const jsonRequest = { ...request, headers: { 'content-type': 'application/json' } };
    const absentBody = bodyPresence.getQueryBodyPresenceQueryOptions({}, { request: jsonRequest, query: { staleTime: Infinity } });
    const nullBody = bodyPresence.getQueryBodyPresenceQueryOptions({ body: null }, { request: jsonRequest, query: { staleTime: Infinity } });
    assert.notEqual(JSON.stringify(absentBody.queryKey), JSON.stringify(nullBody.queryKey), 'omitted JSON body and explicit null must not collide');
    assert.equal((await client.fetchQuery(absentBody)).body.query, 'omitted');
    assert.equal((await client.fetchQuery(nullBody)).body.query, 'null');

    const params = { filter: 'alpha', profile: 'p1', afterId: '' };
    const cursorOptions = credentials.getListCredentialsInfiniteQueryOptions(params, { request });
    assert.equal(cursorOptions.initialPageParam, undefined);
    const firstPage = await client.fetchInfiniteQuery(cursorOptions);
    assert.equal(firstPage.pages.length, 1);
    const pages = new InfiniteQueryObserver(client, cursorOptions);
    const secondPage = await pages.fetchNextPage();
    assert.equal(secondPage.data.pages.length, 2);
    assert.deepEqual(secondPage.data.pageParams, [undefined, 'cursor/+?#%']);
    assert.equal(secondPage.hasNextPage, false);
    assert.equal(params.afterId, '', 'query function must not mutate caller input');
    const credentialRequests = observed.filter(item => item.path === '/credentials' && item.filter === 'alpha');
    assert.equal(credentialRequests[0].after, null);
    assert.equal(credentialRequests[1].after, 'cursor/+?#%');
    assert(credentialRequests.every(item => item.profile === 'p1'));
    const changed = credentials.getListCredentialsInfiniteQueryOptions({ filter: 'beta', profile: 'p2' }, { request });
    assert.notDeepEqual(changed.queryKey, cursorOptions.queryKey);
    assert.equal((await client.fetchInfiniteQuery(changed)).pages[0].body.items[0], 'beta:first');
    const seeded = credentials.getListCredentialsInfiniteQueryOptions({ afterId: 'existing seed', profile: 'p1' }, { request });
    assert.equal(seeded.initialPageParam, 'existing seed');

    const grouped = { route: { workspaceId: 'workspace' }, query: { filter: 'project filter', profile: 'p3' } };
    const groupedOptions = projects.getListProjectsInfiniteQueryOptions(grouped, { request });
    await client.fetchInfiniteQuery(groupedOptions);
    const groupedPages = new InfiniteQueryObserver(client, groupedOptions);
    const groupedSecond = await groupedPages.fetchNextPage();
    assert.equal(groupedSecond.data.pages.length, 2);
    assert.equal(groupedSecond.hasNextPage, false);
    const projectRequests = observed.filter(item => item.path === '/workspaces/workspace/projects');
    assert.deepEqual(projectRequests.map(item => item.after), [null, 'project/cursor ?#%']);
    assert(projectRequests.every(item => item.filter === 'project filter' && item.profile === 'p3'));
    assert.equal(grouped.query.afterId, undefined);
    const next = credentials.getListCredentialsInfiniteQueryOptions({}, { request }).getNextPageParam;
    assert.equal(next({ isSuccessful: true, body: { nextAfterId: 'A' } }, [], 'B', [undefined, 'A', 'B']), undefined);
    assert.equal(next({ isSuccessful: true, body: { nextAfterId: 'B' } }, [], 'B', [undefined, 'B']), undefined);
    const cycleOptions = credentials.getListCredentialsInfiniteQueryOptions({ filter: 'cycle' }, { request });
    await client.fetchInfiniteQuery(cycleOptions);
    const cycleObserver = new InfiniteQueryObserver(client, cycleOptions);
    const cycleUnsubscribe = cycleObserver.subscribe(() => {});
    try {
      assert.equal((await cycleObserver.fetchNextPage()).data.pages.length, 2);
      const rejectedCycle = await cycleObserver.fetchNextPage();
      assert.equal(rejectedCycle.isError, true);
      assert.equal(rejectedCycle.error.message, 'Credential metadata could not be loaded.');
      assert.equal(rejectedCycle.data.pages.length, 2, 'invalid cycle page must never enter query data');
      assert.doesNotThrow(() => cycleObserver.getCurrentResult(), 'observer rendering must not throw from next-page lookup');
      const refetchedCycle = await cycleObserver.refetch();
      assert.equal(refetchedCycle.isSuccess, true, 'existing later page cursors must not falsely reject valid refetch');
      assert.equal(refetchedCycle.data.pages.length, 2);
    } finally { cycleUnsubscribe(); }
    assert.equal(next({ isSuccessful: false, body: { nextAfterId: 'not trusted' } }, [], undefined, [undefined]), undefined);
    assert.equal(next({ isSuccessful: true, body: { nextAfterId: '' } }, [], undefined, [undefined]), undefined);
    const override = () => 'operator cursor';
    const customized = credentials.getListCredentialsInfiniteQueryOptions({}, { query: { initialPageParam: 'operator seed', getNextPageParam: override } });
    assert.equal(customized.initialPageParam, 'operator seed');
    assert.equal(customized.getNextPageParam, override);

    for (const [filter, status] of [['forbidden', 403], ['invalid', 0]]) {
      const failed = credentials.getListCredentialsQueryOptions({ filter }, { request });
      await assert.rejects(client.fetchQuery(failed), error => error.message === 'Credential metadata could not be loaded.' && error.status === status);
      const state = client.getQueryState(failed.queryKey);
      assert.equal(state.data, undefined);
      assert.equal(state.error.response, undefined);
      assert.equal(state.error.request, undefined);
      assert.equal(state.error.config, undefined);
      assert.equal(state.error.cause, undefined);
      assert(!JSON.stringify(state).includes(secret), 'query cache must not retain response or validation failure payloads');
    }
    const failedGraph = graph.getQueryGraphQueryOptions({ body: { query: 'failure', profile: 'p1' } }, { request });
    await assert.rejects(client.fetchQuery(failedGraph), error => error.message === 'Graph query could not be loaded.' && error.status === 500);
    assert.equal(client.getQueryData(failedGraph.queryKey), undefined);

    const slow = credentials.getListCredentialsInfiniteQueryOptions({ filter: 'slow' }, { request });
    const pending = client.fetchInfiniteQuery(slow).then(() => ({ resolved: true }), error => ({ error }));
    await waitUntil(() => observed.some(item => item.filter === 'slow'));
    await client.cancelQueries({ queryKey: slow.queryKey });
    assert((await pending).error, 'cancellation must reject the pending generated request');
    await waitUntil(() => slowClosed);
    assert.equal(client.getQueryData(slow.queryKey), undefined);
    console.log('generated query policies passed');
  } finally {
    unsubscribe?.();
    client.clear();
    agent.destroy();
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    delete global.window;
  }
}
main().catch(error => { console.error(error); process.exitCode = 1; });

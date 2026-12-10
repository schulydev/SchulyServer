type Json = Record<string, any>;

export type ApiParam = { name: string; in: 'path' | 'query'; required: boolean; example: string };

export type ApiOperation = {
  id: string;
  method: string;
  path: string;
  tag: string;
  summary: string;
  description: string;
  scopes: string[];
  params: ApiParam[];
  /** A JSON body example built from the schema, or null when the operation takes no body. */
  body: string | null;
};

const METHODS = ['get', 'post', 'put', 'patch', 'delete'];
const MAX_DEPTH = 5;

function resolve(doc: Json, node: Json | undefined): Json {
  let current = node ?? {};
  for (let i = 0; i < 10 && typeof current['$ref'] === 'string'; i++) {
    const target = (current['$ref'] as string).replace(/^#\//, '').split('/').reduce<any>((n, p) => n?.[p], doc);
    current = target ?? {};
  }
  return current;
}

/** A sample value for a schema: examples and defaults first, then a placeholder per type. */
export function exampleFromSchema(doc: Json, schema: Json | undefined, depth = 0): unknown {
  const node = resolve(doc, schema);
  if (node['example'] !== undefined) return node['example'];
  if (node['default'] !== undefined) return node['default'];
  if (Array.isArray(node['enum']) && node['enum'].length) return node['enum'][0];
  if (depth >= MAX_DEPTH) return null;
  const parts = node['allOf'] ?? node['oneOf'] ?? node['anyOf'];
  if (Array.isArray(parts) && parts.length) {
    if (node['allOf']) return Object.assign({}, ...parts.map((p: Json) => exampleFromSchema(doc, p, depth + 1)));
    return exampleFromSchema(doc, parts[0], depth + 1);
  }
  const type = Array.isArray(node['type']) ? node['type'].find((x: string) => x !== 'null') : node['type'];
  if (type === 'object' || node['properties']) {
    const result: Json = {};
    for (const [key, value] of Object.entries((node['properties'] ?? {}) as Json)) result[key] = exampleFromSchema(doc, value, depth + 1);
    return result;
  }
  if (type === 'array') return [exampleFromSchema(doc, node['items'], depth + 1)];
  if (type === 'integer' || type === 'number') return 0;
  if (type === 'boolean') return false;
  if (type === 'string') {
    if (node['format'] === 'date-time') return '2025-01-01T00:00:00Z';
    if (node['format'] === 'date') return '2025-01-01';
    if (node['format'] === 'uuid') return '00000000-0000-0000-0000-000000000000';
    return 'string';
  }
  return null;
}

/** The operations of an OpenAPI document, grouped later by tag. */
export function parseOperations(doc: Json): ApiOperation[] {
  const result: ApiOperation[] = [];
  for (const [path, item] of Object.entries((doc['paths'] ?? {}) as Json)) {
    const shared = (item['parameters'] ?? []) as Json[];
    for (const method of METHODS) {
      const op = item[method] as Json | undefined;
      if (!op) continue;
      const params: ApiParam[] = [...shared, ...((op['parameters'] ?? []) as Json[])]
        .map((p) => resolve(doc, p))
        .filter((p) => p['in'] === 'path' || p['in'] === 'query')
        .map((p) => {
          const example = exampleFromSchema(doc, p['schema']);
          return { name: p['name'], in: p['in'], required: p['in'] === 'path' || p['required'] === true, example: example === null || typeof example === 'object' ? '' : String(example) };
        });
      const content = resolve(doc, op['requestBody'])['content'] as Json | undefined;
      const jsonBody = content?.['application/json'] ?? content?.['application/*+json'] ?? content?.['text/json'];
      const scopes = Array.isArray(op['x-schuly-scope']) ? (op['x-schuly-scope'] as string[]) : [];
      result.push({
        id: `${method} ${path}`,
        method: method.toUpperCase(),
        path,
        tag: (op['tags'] as string[] | undefined)?.[0] ?? '',
        summary: op['summary'] ?? op['operationId'] ?? '',
        description: op['description'] ?? '',
        scopes,
        params,
        body: jsonBody ? JSON.stringify(exampleFromSchema(doc, jsonBody['schema']), null, 2) : null,
      });
    }
  }
  return result;
}

export function groupByTag(operations: ApiOperation[]): { tag: string; operations: ApiOperation[] }[] {
  const groups = new Map<string, ApiOperation[]>();
  for (const op of operations) groups.set(op.tag, [...(groups.get(op.tag) ?? []), op]);
  return [...groups].map(([tag, list]) => ({ tag, operations: list }));
}

export function matchesFilter(op: ApiOperation, filter: string): boolean {
  const needle = filter.trim().toLowerCase();
  return !needle || `${op.method} ${op.path} ${op.summary} ${op.tag}`.toLowerCase().includes(needle);
}

/** Fills the path parameters and appends the non-empty query parameters. */
export function buildUrl(origin: string, op: Pick<ApiOperation, 'path' | 'params'>, values: Record<string, string>): string {
  const path = op.path.replace(/\{(\w+)\}/g, (_, name: string) => encodeURIComponent(values[name] ?? ''));
  const query = op.params
    .filter((p) => p.in === 'query' && (values[p.name] ?? '') !== '')
    .map((p) => `${encodeURIComponent(p.name)}=${encodeURIComponent(values[p.name])}`)
    .join('&');
  return `${origin}${path}${query ? `?${query}` : ''}`;
}

/** The same call as curl, with a placeholder where the key goes. */
export function buildCurl(method: string, url: string, body: string | null): string {
  const lines = [`curl -X ${method} "${url}"`, `  -H "Authorization: Bearer schuly_pat_YOUR_KEY"`];
  if (body !== null) {
    lines.push(`  -H "Content-Type: application/json"`, `  -d '${body.replace(/'/g, `'\\''`)}'`);
  }
  return lines.join(' \\\n');
}

export function prettyBody(text: string): string {
  try {
    return JSON.stringify(JSON.parse(text), null, 2);
  } catch {
    return text;
  }
}

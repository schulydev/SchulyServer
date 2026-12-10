import { describe, expect, it } from 'vitest';
import { buildCurl, buildUrl, exampleFromSchema, groupByTag, matchesFilter, parseOperations, prettyBody } from './api-tester';

const doc = {
  paths: {
    '/api/Exams/{id}': {
      get: {
        tags: ['Exams'],
        summary: 'One exam',
        'x-schuly-scope': ['Grades:Read'],
        parameters: [
          { name: 'id', in: 'path', required: true, schema: { type: 'integer' } },
          { name: 'from', in: 'query', schema: { type: 'string', format: 'date' } },
        ],
      },
      put: {
        tags: ['Exams'],
        requestBody: { content: { 'application/json': { schema: { $ref: '#/components/schemas/Exam' } } } },
      },
    },
  },
  components: { schemas: { Exam: { type: 'object', properties: { title: { type: 'string' }, marks: { type: 'array', items: { type: 'number' } }, kind: { enum: ['a', 'b'] } } } } },
};

describe('api tester', () => {
  it('builds an example from a schema, following refs', () => {
    expect(exampleFromSchema(doc, { $ref: '#/components/schemas/Exam' })).toEqual({ title: 'string', marks: [0], kind: 'a' });
  });

  it('lists operations with params, scopes and body', () => {
    const ops = parseOperations(doc);
    expect(ops.map((o) => o.id)).toEqual(['get /api/Exams/{id}', 'put /api/Exams/{id}']);
    expect(ops[0].scopes).toEqual(['Grades:Read']);
    expect(ops[0].params.map((p) => [p.name, p.in, p.required])).toEqual([['id', 'path', true], ['from', 'query', false]]);
    expect(ops[0].body).toBeNull();
    expect(JSON.parse(ops[1].body!)).toEqual({ title: 'string', marks: [0], kind: 'a' });
    expect(groupByTag(ops)).toHaveLength(1);
  });

  it('filters by method, path and summary', () => {
    const [op] = parseOperations(doc);
    expect(matchesFilter(op, 'one exam')).toBe(true);
    expect(matchesFilter(op, 'GET /api')).toBe(true);
    expect(matchesFilter(op, 'mail')).toBe(false);
  });

  it('fills path params, encodes and skips empty query params', () => {
    const [op] = parseOperations(doc);
    expect(buildUrl('https://x', op, { id: 'a/b', from: '' })).toBe('https://x/api/Exams/a%2Fb');
    expect(buildUrl('https://x', op, { id: '1', from: '2025-01-01' })).toBe('https://x/api/Exams/1?from=2025-01-01');
  });

  it('writes a curl command with a key placeholder only', () => {
    const curl = buildCurl('POST', 'https://x/a', '{"a":"it\'s"}');
    expect(curl).toContain('schuly_pat_YOUR_KEY');
    expect(curl).toContain('Content-Type');
    expect(buildCurl('GET', 'https://x/a', null)).not.toContain('-d');
  });

  it('pretty-prints JSON and leaves other text alone', () => {
    expect(prettyBody('{"a":1}')).toBe('{\n  "a": 1\n}');
    expect(prettyBody('nope')).toBe('nope');
  });
});

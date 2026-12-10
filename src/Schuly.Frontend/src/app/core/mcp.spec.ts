import { describe, expect, it } from 'vitest';
import { activityLabel } from '../pages/mcp/format';
import { curlExample, cursorInstallLink, mcpClientGuides, mcpUrl, publicOpenApiUrl, vscodeInstallLink } from './mcp-clients';
import { fullAccessPreset, readOnlyPreset, samePermissions, schoolDataPreset, summarize, withLevel } from './mcp-permissions';
import { safeReturnUrl } from './return-url';

describe('permission presets', () => {
  it('the default reads school data only and allows no Microsoft account', () => {
    const set = schoolDataPreset();
    expect(set.areas.Grades).toBe('Read');
    expect(set.areas.Absences).toBe('Read');
    expect(set.areas.Calendar).toBe('Read');
    expect(set.areas.Mail).toBeUndefined();
    expect(set.areas.Teams).toBeUndefined();
    expect(set.areas.Drive).toBeUndefined();
    expect(set.areas.OneNote).toBeUndefined();
    expect(set.microsoftAccountIds).toEqual([]);
    expect(set.allowDestructive).toBe(false);
  });

  it('turning on a Microsoft area also opens the accounts, or it would find nothing', () => {
    expect(withLevel(schoolDataPreset(), 'Mail', 'Read').microsoftAccountIds).toBeNull();
    expect(withLevel({ ...schoolDataPreset(), microsoftAccountIds: ['a'] }, 'Mail', 'Read').microsoftAccountIds).toEqual(['a']);
    expect(withLevel(schoolDataPreset(), 'Grades', 'Off').microsoftAccountIds).toEqual([]);
  });

  it('read-only reads everything and never writes or deletes', () => {
    const set = readOnlyPreset();
    expect(Object.values(set.areas).every((level) => level === 'Read')).toBe(true);
    expect(set.allowDestructive).toBe(false);
    expect(set.microsoftAccountIds).toBeNull();
  });

  it('full access writes only where supported and allows deleting', () => {
    const set = fullAccessPreset();
    expect(set.areas.Mail).toBe('ReadWrite');
    expect(set.areas.Absences).toBe('ReadWrite');
    expect(set.areas.Teams).toBe('ReadWrite');
    expect(set.areas.Grades).toBe('Read');
    expect(set.allowDestructive).toBe(true);
  });

  it('drops deleting when the last write permission is removed', () => {
    let set = fullAccessPreset();
    for (const area of ['Mail', 'Absences', 'Teams', 'OneNote'] as const) set = withLevel(set, area, 'Read');
    expect(set.allowDestructive).toBe(false);
  });
});

describe('summarize', () => {
  it('omits areas that are off and says so when nothing is left', () => {
    expect(summarize({ areas: { Grades: 'Off' }, allowDestructive: false, microsoftAccountIds: null })).toEqual([
      'No access',
    ]);
  });

  it('lists levels and deleting', () => {
    const chips = summarize({
      areas: { Grades: 'Read', Mail: 'ReadWrite' },
      allowDestructive: true,
      microsoftAccountIds: null,
    });
    expect(chips).toEqual(['Grades: read', 'Mail: read & write', 'Deleting allowed']);
  });

  it('compares sets regardless of account order', () => {
    const a = { ...readOnlyPreset(), microsoftAccountIds: ['1', '2'] };
    const b = { ...readOnlyPreset(), microsoftAccountIds: ['2', '1'] };
    expect(samePermissions(a, b)).toBe(true);
    expect(samePermissions(a, readOnlyPreset())).toBe(false);
  });
});

describe('client deep links', () => {
  const url = mcpUrl('https://app.schuly.dev');

  it('builds the server url from the origin', () => {
    expect(url).toBe('https://app.schuly.dev/mcp');
  });

  it('encodes the Cursor config as base64 json', () => {
    const link = cursorInstallLink(url);
    const config = new URL(link).searchParams.get('config')!;
    expect(link.startsWith('cursor://anysphere.cursor-deeplink/mcp/install?name=schuly&config=')).toBe(true);
    expect(JSON.parse(atob(config))).toEqual({ url });
  });

  it('encodes the VS Code config as json', () => {
    const link = vscodeInstallLink(url);
    expect(link.startsWith('vscode:mcp/install?')).toBe(true);
    expect(JSON.parse(decodeURIComponent(link.slice('vscode:mcp/install?'.length)))).toEqual({
      name: 'schuly',
      type: 'http',
      url,
    });
  });

  it('never puts a key in an install link', () => {
    for (const guide of mcpClientGuides(url)) expect(guide.installLink?.href ?? '').not.toContain('schuly_pat_');
  });
});

describe('safeReturnUrl', () => {
  it('accepts same-origin paths with a query', () => {
    expect(safeReturnUrl('/connect/authorize?client_id=a&state=b')).toBe('/connect/authorize?client_id=a&state=b');
  });

  it('rejects other origins', () => {
    expect(safeReturnUrl('https://evil.example')).toBeNull();
    expect(safeReturnUrl('//evil.example')).toBeNull();
    expect(safeReturnUrl(undefined)).toBeNull();
  });
});

describe('public API', () => {
  it('points at the public OpenAPI document of the same origin', () => {
    expect(publicOpenApiUrl('https://schuly.example')).toBe('https://schuly.example/openapi/public.json');
  });

  it('shows a bearer call with a placeholder key', () => {
    const curl = curlExample('https://schuly.example');
    expect(curl).toContain('Authorization: Bearer schuly_pat_');
    expect(curl).toContain('https://schuly.example/api/');
  });
});

describe('activityLabel', () => {
  it('shows method and route for REST calls and the tool name for MCP', () => {
    expect(activityLabel({ toolName: '/api/Exams', surface: 'rest', method: 'GET', routePattern: '/api/Exams' })).toBe('GET /api/Exams');
    expect(activityLabel({ toolName: 'list_grades', surface: 'mcp' })).toBe('list_grades');
    expect(activityLabel({ toolName: 'list_grades' })).toBe('list_grades');
  });
});

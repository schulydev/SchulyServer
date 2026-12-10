import { describe, expect, it } from 'vitest';
import en from '../../../public/i18n/en.json';
import { orderProviders } from './external-providers';

const provider = (key: string) => ({ key, display_name: key });

describe('orderProviders', () => {
  it('lists Apple first and keeps the server order for the rest', () => {
    expect(orderProviders([provider('google'), provider('apple'), provider('microsoft')]).map((p) => p.key)).toEqual(['apple', 'google', 'microsoft']);
  });

  it('leaves a list without Apple alone', () => {
    expect(orderProviders([provider('google')]).map((p) => p.key)).toEqual(['google']);
  });
});

describe('sign-up refusal text', () => {
  it('is our own sentence', () => {
    expect(en.auth.external.sign_up_refused).toBe('New Schuly accounts can only be created from a network in Switzerland.');
  });
});

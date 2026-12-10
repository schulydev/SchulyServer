import { TranslatePipe } from '@ngx-translate/core';
import { t } from '../../core/i18n';
import { DOCUMENT } from '@angular/common';
import { Component, computed, inject, signal } from '@angular/core';
import { NgIcon, provideIcons } from '@ng-icons/core';
import { lucideEye, lucideEyeOff, lucideSearch, lucideSend } from '@ng-icons/lucide';
import { HlmAlertImports } from '@spartan-ng/helm/alert';
import { HlmBadge } from '@spartan-ng/helm/badge';
import { HlmButton } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { HlmInput } from '@spartan-ng/helm/input';
import { HlmSpinner } from '@spartan-ng/helm/spinner';
import { HlmTextarea } from '@spartan-ng/helm/textarea';
import { ApiOperation, buildCurl, buildUrl, groupByTag, matchesFilter, parseOperations, prettyBody } from '../../core/api-tester';
import { publicOpenApiUrl } from '../../core/mcp-clients';
import { CopyBlock } from '../../shared/copy-block';

type Result = { status: number; statusText: string; ms: number; body: string };

/** Try the public API from the browser. Requests go out with plain fetch, no cookies and none of the app's interceptors, so they test the key and not the signed-in session. */
@Component({
  selector: 'app-api-tester-card',
  imports: [TranslatePipe, HlmAlertImports, HlmBadge, HlmButton, HlmCardImports, HlmInput, HlmSpinner, HlmTextarea, NgIcon, CopyBlock],
  providers: [provideIcons({ lucideEye, lucideEyeOff, lucideSearch, lucideSend })],
  template: `
    <section hlmCard>
      <div hlmCardHeader>
        <h2 hlmCardTitle>{{ 'api.tester.title' | translate }}</h2>
        <p hlmCardDescription>{{ 'api.tester.description' | translate }}</p>
      </div>
      <div hlmCardContent class="flex flex-col gap-4">
        <div class="flex flex-col gap-2">
          <label class="text-sm font-medium" for="api-tester-key">{{ 'api.tester.key' | translate }}</label>
          <div class="flex items-center gap-2">
            <input
              hlmInput
              id="api-tester-key"
              class="min-w-0 flex-1 font-mono text-sm"
              autocomplete="off"
              spellcheck="false"
              placeholder="schuly_pat_..."
              [type]="showKey() ? 'text' : 'password'"
              [value]="key()"
              (input)="key.set($any($event.target).value)"
            />
            <button
              hlmBtn
              variant="outline"
              size="icon"
              type="button"
              [attr.aria-label]="(showKey() ? 'api.tester.hideKey' : 'api.tester.showKey') | translate"
              [attr.aria-pressed]="showKey()"
              (click)="showKey.set(!showKey())"
            >
              <ng-icon [name]="showKey() ? 'lucideEyeOff' : 'lucideEye'" aria-hidden="true" />
            </button>
          </div>
          <p class="text-muted-foreground text-xs">{{ 'api.tester.keyHint' | translate }}</p>
        </div>

        @if (loading()) {
          <hlm-spinner [attr.aria-label]="'api.tester.loading' | translate" />
        } @else if (loadError()) {
          <div hlmAlert variant="destructive" role="alert">
            <p hlmAlertDescription>{{ 'api.tester.loadFailed' | translate }}</p>
          </div>
        } @else {
          <div class="relative">
            <ng-icon name="lucideSearch" class="text-muted-foreground pointer-events-none absolute start-3 top-1/2 -translate-y-1/2" aria-hidden="true" />
            <input
              hlmInput
              type="search"
              class="w-full ps-9"
              [attr.aria-label]="'api.tester.filter' | translate"
              [placeholder]="'api.tester.filter' | translate"
              [value]="filter()"
              (input)="filter.set($any($event.target).value)"
            />
          </div>

          <div class="max-h-72 overflow-y-auto rounded-lg border" role="region" tabindex="0" [attr.aria-label]="'api.tester.operations' | translate">
            @for (group of groups(); track group.tag) {
              <h3 class="bg-muted text-muted-foreground sticky top-0 px-3 py-1.5 text-xs font-medium">{{ group.tag }}</h3>
              <ul class="divide-y">
                @for (op of group.operations; track op.id) {
                  <li>
                    <button
                      type="button"
                      class="hover:bg-accent focus-visible:ring-ring flex w-full items-center gap-2 px-3 py-2 text-start text-sm outline-none focus-visible:ring-2"
                      [class.bg-accent]="selected()?.id === op.id"
                      [attr.aria-current]="selected()?.id === op.id"
                      (click)="select(op)"
                    >
                      <span hlmBadge [variant]="op.method === 'GET' ? 'secondary' : 'outline'" class="w-14 shrink-0 justify-center font-mono">{{ op.method }}</span>
                      <span class="min-w-0 flex-1 truncate font-mono text-xs">{{ op.path }}</span>
                      <span class="text-muted-foreground hidden truncate text-xs sm:inline">{{ op.summary }}</span>
                    </button>
                  </li>
                }
              </ul>
            } @empty {
              <p class="text-muted-foreground p-3 text-sm">{{ 'api.tester.noMatch' | translate }}</p>
            }
          </div>
        }

        @if (selected(); as op) {
          <div class="flex flex-col gap-4 rounded-lg border p-3">
            <div class="flex flex-col gap-1">
              <p class="text-sm font-medium">
                <span class="font-mono">{{ op.method }} {{ op.path }}</span>
              </p>
              @if (op.description) {
                <p class="text-muted-foreground text-sm whitespace-pre-line">{{ op.description }}</p>
              }
              @if (op.scopes.length) {
                <p class="text-xs">
                  {{ 'api.tester.needs' | translate }}
                  @for (scope of op.scopes; track scope) {
                    <span hlmBadge variant="outline" class="ms-1 font-mono">{{ scope }}</span>
                  }
                </p>
              }
            </div>

            @for (param of op.params; track param.name) {
              <div class="flex flex-col gap-1">
                <label class="text-sm font-medium" [for]="'api-param-' + param.name">
                  <span class="font-mono">{{ param.name }}</span>
                  <span class="text-muted-foreground ms-2 text-xs font-normal">
                    {{ (param.in === 'path' ? 'api.tester.path' : 'api.tester.query') | translate }}{{ param.required ? ', ' + ('api.tester.required' | translate) : '' }}
                  </span>
                </label>
                <input hlmInput class="font-mono text-sm" [id]="'api-param-' + param.name" [value]="values()[param.name] ?? ''" (input)="setValue(param.name, $any($event.target).value)" />
              </div>
            }

            @if (op.body !== null) {
              <div class="flex flex-col gap-1">
                <label class="text-sm font-medium" for="api-tester-body">{{ 'api.tester.body' | translate }}</label>
                <textarea hlmTextarea id="api-tester-body" rows="8" class="font-mono text-xs" spellcheck="false" [value]="body()" (input)="body.set($any($event.target).value)"></textarea>
              </div>
            }

            <div>
              <button hlmBtn type="button" [disabled]="sending()" (click)="send()">
                @if (sending()) {
                  <hlm-spinner aria-hidden="true" />
                } @else {
                  <ng-icon name="lucideSend" aria-hidden="true" />
                }
                {{ 'api.tester.send' | translate }}
              </button>
            </div>

            <div aria-live="polite" role="status" class="flex flex-col gap-3">
              @if (sendError(); as message) {
                <div hlmAlert variant="destructive">
                  <p hlmAlertDescription>{{ message }}</p>
                </div>
              }
              @if (result(); as r) {
                <p class="text-sm">
                  <span hlmBadge [variant]="r.status < 400 ? 'secondary' : 'destructive'" class="font-mono">{{ r.status }} {{ r.statusText }}</span>
                  <span class="text-muted-foreground ms-2 text-xs">{{ 'api.tester.duration' | translate: { ms: r.ms } }}</span>
                </p>
                @if (hint(r.status); as text) {
                  <p class="text-muted-foreground text-sm">{{ text }}</p>
                }
                @if (r.body) {
                  <app-copy-block [text]="r.body" [label]="'api.tester.response' | translate" />
                }
              }
            </div>

            <div class="flex flex-col gap-1">
              <p class="text-sm font-medium">{{ 'api.tester.curl' | translate }}</p>
              <app-copy-block [text]="curl()" [label]="'api.tester.curl' | translate" />
            </div>
          </div>
        }
      </div>
    </section>
  `,
})
export class ApiTesterCard {
  private readonly origin = inject(DOCUMENT).location.origin;

  // The key lives in this component only: not stored, not logged.
  protected readonly key = signal('');
  protected readonly showKey = signal(false);
  protected readonly operations = signal<ApiOperation[]>([]);
  protected readonly loading = signal(true);
  protected readonly loadError = signal(false);
  protected readonly filter = signal('');
  protected readonly selected = signal<ApiOperation | null>(null);
  protected readonly values = signal<Record<string, string>>({});
  protected readonly body = signal('');
  protected readonly sending = signal(false);
  protected readonly result = signal<Result | null>(null);
  protected readonly sendError = signal('');

  protected readonly groups = computed(() => groupByTag(this.operations().filter((op) => matchesFilter(op, this.filter()))));
  protected readonly curl = computed(() => {
    const op = this.selected();
    return op ? buildCurl(op.method, buildUrl(this.origin, op, this.values()), op.body === null ? null : this.body()) : '';
  });

  constructor() {
    void this.load();
  }

  private async load(): Promise<void> {
    try {
      const response = await fetch(publicOpenApiUrl(this.origin), { credentials: 'omit' });
      if (!response.ok) throw new Error();
      this.operations.set(parseOperations(await response.json()));
    } catch {
      this.loadError.set(true);
    } finally {
      this.loading.set(false);
    }
  }

  protected select(op: ApiOperation): void {
    this.selected.set(op);
    this.values.set(Object.fromEntries(op.params.map((p) => [p.name, p.example])));
    this.body.set(op.body ?? '');
    this.result.set(null);
    this.sendError.set('');
  }

  protected setValue(name: string, value: string): void {
    this.values.update((current) => ({ ...current, [name]: value }));
  }

  protected hint(status: number): string {
    if (status === 401) return t('api.tester.hint401');
    if (status === 403) return t('api.tester.hint403');
    if (status === 429) return t('api.tester.hint429');
    return '';
  }

  protected async send(): Promise<void> {
    const op = this.selected();
    if (!op) return;
    this.result.set(null);
    this.sendError.set('');
    if (!this.key().trim()) {
      this.sendError.set(t('api.tester.needKey'));
      return;
    }
    const missing = op.params.find((p) => p.required && !(this.values()[p.name] ?? '').trim());
    if (missing) {
      this.sendError.set(t('api.tester.needParam', { name: missing.name }));
      return;
    }
    const headers: Record<string, string> = { Authorization: `Bearer ${this.key().trim()}`, Accept: 'application/json' };
    let payload: string | undefined;
    if (op.body !== null) {
      try {
        JSON.parse(this.body());
      } catch {
        this.sendError.set(t('api.tester.badJson'));
        return;
      }
      headers['Content-Type'] = 'application/json';
      payload = this.body();
    }
    this.sending.set(true);
    const started = performance.now();
    try {
      // Plain fetch with credentials omitted: no cookies, no app interceptors.
      const response = await fetch(buildUrl(this.origin, op, this.values()), { method: op.method, headers, body: payload, credentials: 'omit' });
      const text = await response.text();
      this.result.set({ status: response.status, statusText: response.statusText, ms: Math.round(performance.now() - started), body: prettyBody(text) });
    } catch {
      this.sendError.set(t('api.tester.networkError'));
    } finally {
      this.sending.set(false);
    }
  }
}

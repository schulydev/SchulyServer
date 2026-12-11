import { Component, OnInit, inject, signal } from '@angular/core';
import { TranslatePipe } from '@ngx-translate/core';
import { siApple } from 'simple-icons';
import { HlmButton } from '@spartan-ng/helm/button';
import { HlmSeparator } from '@spartan-ng/helm/separator';
import { firstValueFrom } from 'rxjs';
import { AuthApi, SignInProvider } from '../core/auth-api';
import { beginExternalSignIn } from '../core/external-sign-in';

const LAST_USED_KEY = 'schuly.lastSignInProvider';

/** The provider this browser signed in with last; storage can be blocked (private mode), so failures mean "none". */
const readLastUsed = (): string | null => {
  try {
    return localStorage.getItem(LAST_USED_KEY);
  } catch {
    return null;
  }
};

/** Apple first, then the rest in the order the server lists them. */
export const orderProviders = (providers: SignInProvider[]): SignInProvider[] => [
  ...providers.filter((p) => p.key === 'apple'),
  ...providers.filter((p) => p.key !== 'apple'),
];

/** The "or" divider and one button per configured sign-in provider. Both finish on /login, which owns the return trip. */
@Component({
  selector: 'app-external-providers',
  imports: [HlmButton, HlmSeparator, TranslatePipe],
  template: `
    @if (providers().length) {
      <div class="my-4 flex items-center gap-3">
        <hlm-separator class="flex-1" />
        <span class="text-muted-foreground text-xs">{{ 'auth.login.or' | translate }}</span>
        <hlm-separator class="flex-1" />
      </div>
      <div class="flex flex-col gap-2">
        @for (provider of providers(); track provider.key) {
          <div class="relative">
            @if (provider.key === 'apple') {
              <button
                hlmBtn
                size="lg"
                type="button"
                class="w-full bg-black text-white hover:bg-black/85 dark:bg-white dark:text-black dark:hover:bg-white/85"
                [disabled]="redirecting()"
                (click)="signInWith(provider.key)"
              >
                <svg
                  viewBox="0 0 24 24"
                  class="size-4"
                  fill="currentColor"
                  focusable="false"
                  aria-hidden="true"
                >
                  <path [attr.d]="applePath" />
                </svg>
                {{ 'auth.login.continueWith' | translate: { name: provider.display_name } }}
              </button>
            } @else {
              <button
                hlmBtn
                variant="outline"
                size="lg"
                type="button"
                class="w-full"
                [disabled]="redirecting()"
                (click)="signInWith(provider.key)"
              >
                @if (provider.icon_url) {
                  <img [src]="provider.icon_url" alt="" class="size-4" />
                }
                {{ 'auth.login.continueWith' | translate: { name: provider.display_name } }}
              </button>
            }
            @if (provider.key === lastUsed) {
              <span
                class="bg-primary text-primary-foreground pointer-events-none absolute top-0 right-0 rounded-tr-md rounded-bl-md px-1.5 py-px text-[10px] leading-tight font-medium"
                >{{ 'auth.login.lastUsed' | translate }}</span
              >
            }
          </div>
        }
      </div>
    }
  `,
})
export class ExternalProviders implements OnInit {
  private readonly api = inject(AuthApi);
  protected readonly applePath = siApple.path;
  protected readonly providers = signal<SignInProvider[]>([]);
  protected readonly redirecting = signal(false);
  protected readonly lastUsed = readLastUsed();

  async ngOnInit(): Promise<void> {
    this.providers.set(orderProviders(await firstValueFrom(this.api.providers()).catch(() => [])));
  }

  protected async signInWith(provider: string): Promise<void> {
    this.redirecting.set(true);
    try {
      localStorage.setItem(LAST_USED_KEY, provider);
    } catch {
      // storage blocked: just no badge next time
    }
    await beginExternalSignIn(provider, '/login');
  }
}

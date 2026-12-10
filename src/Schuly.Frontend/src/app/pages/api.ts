import { TranslatePipe } from '@ngx-translate/core';
import { DOCUMENT } from '@angular/common';
import { Component, inject } from '@angular/core';
import { NgIcon, provideIcons } from '@ng-icons/core';
import { lucideExternalLink } from '@ng-icons/lucide';
import { HlmButton } from '@spartan-ng/helm/button';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { curlExample, publicOpenApiUrl } from '../core/mcp-clients';
import { CopyBlock } from '../shared/copy-block';
import { ApiKeysCard } from './api/api-keys-card';
import { ApiTesterCard } from './api/api-tester-card';

@Component({
  selector: 'app-api',
  imports: [TranslatePipe, HlmButton, HlmCardImports, NgIcon, CopyBlock, ApiKeysCard, ApiTesterCard],
  providers: [provideIcons({ lucideExternalLink })],
  template: `
    <div class="mx-auto flex w-full max-w-3xl flex-col gap-6 p-4 lg:p-6">
      <app-api-keys-card />

      <section hlmCard>
        <div hlmCardHeader>
          <h2 hlmCardTitle>{{ 'mcp.api.title' | translate }}</h2>
          <p hlmCardDescription>{{ 'mcp.api.description' | translate }}</p>
        </div>
        <div hlmCardContent class="flex flex-col gap-4">
          <app-copy-block [text]="specUrl" [label]="'mcp.api.spec' | translate" [single]="true" />
          <a hlmBtn variant="outline" class="self-start" [href]="specUrl" target="_blank" rel="noopener">
            <ng-icon name="lucideExternalLink" aria-hidden="true" />
            {{ 'mcp.api.openSpec' | translate }}
          </a>
          <p class="text-sm">{{ 'mcp.api.curlHint' | translate }}</p>
          <app-copy-block [text]="curl" [label]="'mcp.api.curl' | translate" [single]="true" />
          <p class="text-muted-foreground text-xs">{{ 'mcp.api.limits' | translate }}</p>
        </div>
      </section>

      <app-api-tester-card />
    </div>
  `,
})
export class Api {
  private readonly origin = inject(DOCUMENT).location.origin;
  protected readonly specUrl = publicOpenApiUrl(this.origin);
  protected readonly curl = curlExample(this.origin);
}

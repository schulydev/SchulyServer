import { TranslatePipe } from '@ngx-translate/core';
import { DOCUMENT } from '@angular/common';
import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { HlmCardImports } from '@spartan-ng/helm/card';
import { mcpUrl } from '../core/mcp-clients';
import { CopyBlock } from '../shared/copy-block';
import { McpClientsCard } from './mcp/mcp-clients-card';
import { McpConnectionsCard } from './mcp/mcp-connections-card';

@Component({
  selector: 'app-mcp',
  imports: [TranslatePipe, RouterLink, HlmCardImports, CopyBlock, McpClientsCard, McpConnectionsCard],
  template: `
    <div class="mx-auto flex w-full max-w-3xl flex-col gap-6 p-4 lg:p-6">
      <p class="text-muted-foreground text-sm">
        {{ 'mcp.intro' | translate }}
      </p>

      <section hlmCard>
        <div hlmCardHeader>
          <h2 hlmCardTitle>{{ 'mcp.serverUrl' | translate }}</h2>
          <p hlmCardDescription>{{ 'mcp.serverUrlHint' | translate }}</p>
        </div>
        <div hlmCardContent>
          <app-copy-block [text]="url" [label]="'mcp.serverUrl' | translate" [single]="true" />
        </div>
      </section>

      <app-mcp-clients-card />
      <app-mcp-connections-card />
      <p class="text-muted-foreground text-sm">
        {{ 'mcp.apiHint' | translate }}
        <a routerLink="/developer/api" class="text-foreground underline underline-offset-4">{{ 'mcp.apiHintLink' | translate }}</a>
      </p>
    </div>
  `,
})
export class Mcp {
  private readonly origin = inject(DOCUMENT).location.origin;
  protected readonly url = mcpUrl(this.origin);
}

import { HttpClient } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import * as signalR from '@microsoft/signalr';
import { firstValueFrom } from 'rxjs';
import {
  AccountDashboard,
  CreateAccountRequest,
  DashboardSummary,
  DropConfigItem,
  DropConfigResponse,
  DropRecord,
  SteamItemDescription
} from '../models/dashboard.models';

export type ConnectionState = 'connected' | 'reconnecting' | 'disconnected';

const MAX_LOG_LINES = 500;

@Injectable({ providedIn: 'root' })
export class DashboardService {
  private readonly http = inject(HttpClient);
  private readonly apiBase = this.resolveApiBase();
  private hubConnection: signalR.HubConnection | null = null;
  private readonly subscribedLogAccounts = new Set<string>();

  readonly accounts = signal<AccountDashboard[]>([]);
  readonly totalDrops = signal<number>(0);
  readonly connectionState = signal<ConnectionState>('disconnected');
  readonly loading = signal<boolean>(false);

  readonly dropsByAccount = signal<Record<string, DropRecord[]>>({});
  readonly logsByAccount = signal<Record<string, string[]>>({});

  readonly summary = computed(() => {
    const list = this.accounts();
    let idleBots = 0;
    let errorBots = 0;
    let completedBots = 0;
    let disabledBots = 0;
    let inProgressBots = 0;

    for (const acc of list) {
      switch (acc.status) {
        case 'Idle':
          idleBots++;
          break;
        case 'Error':
          errorBots++;
          break;
        case 'DropOnceAndStop':
          completedBots++;
          break;
        case 'Disabled':
          disabledBots++;
          break;
        default:
          inProgressBots++;
          break;
      }
    }

    return {
      totalBots: list.length,
      idleBots,
      inProgressBots,
      completedBots,
      errorBots,
      disabledBots,
      totalDrops: this.totalDrops()
    };
  });

  private resolveApiBase(): string {
    if (typeof window !== 'undefined' && window.location.port === '4200') {
      return 'http://localhost:7832';
    }
    return '';
  }

  async init(): Promise<void> {
    await this.loadDashboard();
    await this.startSignalR();
  }

  async loadDashboard(): Promise<void> {
    this.loading.set(true);
    try {
      const data = await firstValueFrom(
        this.http.get<DashboardSummary>(`${this.apiBase}/api/Account/dashboard`)
      );
      this.accounts.set(data.accounts);
      this.totalDrops.set(data.totalDrops);
    } finally {
      this.loading.set(false);
    }
  }

  async loadAccountDrops(accountName: string): Promise<void> {
    const drops = await firstValueFrom(
      this.http.get<DropRecord[]>(`${this.apiBase}/api/Account/${encodeURIComponent(accountName)}/drops`)
    );
    this.dropsByAccount.update((map) => ({
      ...map,
      [accountName]: drops
    }));
  }

  async loadAccountLogs(accountName: string): Promise<void> {
    const logs = await firstValueFrom(
      this.http.get<string[]>(`${this.apiBase}/api/Account/${encodeURIComponent(accountName)}/logs`)
    );
    this.logsByAccount.update((map) => ({
      ...map,
      [accountName]: logs
    }));
  }

  async subscribeAccountLogs(accountName: string): Promise<void> {
    this.subscribedLogAccounts.add(accountName);
    if (this.hubConnection?.state === signalR.HubConnectionState.Connected) {
      await this.hubConnection.invoke('SubscribeAccountLogs', accountName);
    }
  }

  async unsubscribeAccountLogs(accountName: string): Promise<void> {
    this.subscribedLogAccounts.delete(accountName);
    if (this.hubConnection?.state === signalR.HubConnectionState.Connected) {
      await this.hubConnection.invoke('UnsubscribeAccountLogs', accountName);
    }
  }

  async createAccount(request: CreateAccountRequest): Promise<AccountDashboard> {
    const created = await firstValueFrom(
      this.http.post<AccountDashboard>(`${this.apiBase}/api/Account`, request)
    );
    this.upsertAccount(created);
    return created;
  }

  async addApps(accountName: string, appIds: number[]): Promise<{ sentToActiveWorker: boolean }> {
    return firstValueFrom(
      this.http.post<{ sentToActiveWorker: boolean }>(
        `${this.apiBase}/api/Account/${encodeURIComponent(accountName)}/addApps`,
        { appIds }
      )
    );
  }

  async addPackage(accountName: string, packageId: number): Promise<{ sentToActiveWorker: boolean }> {
    return firstValueFrom(
      this.http.post<{ sentToActiveWorker: boolean }>(
        `${this.apiBase}/api/Account/${encodeURIComponent(accountName)}/addPackage`,
        { packageId }
      )
    );
  }

  async resetAndRelogin(accountName: string): Promise<AccountDashboard> {
    const updated = await firstValueFrom(
      this.http.post<AccountDashboard>(
        `${this.apiBase}/api/Account/${encodeURIComponent(accountName)}/resetAndRelogin`,
        {}
      )
    );
    this.logsByAccount.update((map) => ({
      ...map,
      [accountName]: []
    }));
    this.upsertAccount(updated);
    return updated;
  }

  async setAccountEnabled(accountName: string, enabled: boolean): Promise<AccountDashboard> {
    const updated = await firstValueFrom(
      this.http.post<AccountDashboard>(
        `${this.apiBase}/api/Account/${encodeURIComponent(accountName)}/setEnabled`,
        { enabled }
      )
    );
    this.upsertAccount(updated);
    return updated;
  }

  async loadDropConfig(): Promise<DropConfigResponse> {
    return firstValueFrom(
      this.http.get<DropConfigResponse>(`${this.apiBase}/api/Account/dropConfig`)
    );
  }

  async saveDropConfig(dropConfig: DropConfigItem[]): Promise<DropConfigResponse> {
    return firstValueFrom(
      this.http.put<DropConfigResponse>(`${this.apiBase}/api/Account/dropConfig`, { dropConfig })
    );
  }

  private async startSignalR(): Promise<void> {
    if (this.hubConnection) {
      return;
    }

    const connection = new signalR.HubConnectionBuilder()
      .withUrl(`${this.apiBase}/ui-hub`)
      .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
      .configureLogging(signalR.LogLevel.Warning)
      .build();

    connection.on('AccountUpdated', (account: AccountDashboard) => {
      this.upsertAccount(account);
    });

    connection.on(
      'DropAdded',
      (accountName: string, drop: DropRecord, accountDropCount: number, totalDropCount: number) => {
        this.totalDrops.set(totalDropCount);
        this.accounts.update((list) =>
          list.map((acc) =>
            acc.name.toLowerCase() === accountName.toLowerCase()
              ? { ...acc, lastDrop: drop, dropCount: accountDropCount }
              : acc
          )
        );
        this.dropsByAccount.update((map) => {
          const existing = map[accountName];
          if (!existing) {
            return map;
          }
          return {
            ...map,
            [accountName]: [drop, ...existing]
          };
        });
      }
    );

    connection.on('ItemMappingsUpdated', (items: SteamItemDescription[]) => {
      if (!items || items.length === 0) {
        return;
      }
      this.applyItemMappings(items);
    });

    connection.on('WorkerLog', (accountName: string, line: string) => {
      this.logsByAccount.update((map) => {
        const current = map[accountName] ?? [];
        const next = current.length >= MAX_LOG_LINES
          ? [...current.slice(current.length - MAX_LOG_LINES + 1), line]
          : [...current, line];
        return {
          ...map,
          [accountName]: next
        };
      });
    });

    connection.onreconnecting(() => {
      this.connectionState.set('reconnecting');
    });

    connection.onreconnected(async () => {
      this.connectionState.set('connected');
      await this.loadDashboard();
      for (const name of this.subscribedLogAccounts) {
        try {
          await connection.invoke('SubscribeAccountLogs', name);
        } catch {
          // ignore
        }
      }
    });

    connection.onclose(() => {
      this.connectionState.set('disconnected');
    });

    this.hubConnection = connection;

    try {
      await connection.start();
      this.connectionState.set('connected');
      for (const name of this.subscribedLogAccounts) {
        await connection.invoke('SubscribeAccountLogs', name);
      }
    } catch {
      this.connectionState.set('disconnected');
    }
  }

  private applyItemMappings(items: SteamItemDescription[]): void {
    const lookup = new Map<string, SteamItemDescription>();
    for (const item of items) {
      lookup.set(`${item.appId}:${item.itemDefId.trim().toLowerCase()}`, item);
    }

    const enrichDrop = (drop: DropRecord): DropRecord => {
      const appId = drop.appId ?? this.extractAppId(drop.game);
      if (!appId || !drop.itemDef) {
        return drop;
      }
      const matched = lookup.get(`${appId}:${drop.itemDef.trim().toLowerCase()}`);
      if (!matched) {
        return drop;
      }
      return {
        ...drop,
        appId,
        itemName: matched.name,
        rarity: matched.rarity ?? null,
        rarityTier: matched.rarityTier,
        rarityColor: matched.color ?? null,
        iconUrl: matched.iconUrl ?? null
      };
    };

    this.accounts.update((list) =>
      list.map((acc) =>
        acc.lastDrop ? { ...acc, lastDrop: enrichDrop(acc.lastDrop) } : acc
      )
    );

    this.dropsByAccount.update((map) => {
      const next: Record<string, DropRecord[]> = {};
      for (const [accName, drops] of Object.entries(map)) {
        next[accName] = drops.map(enrichDrop);
      }
      return next;
    });
  }

  private extractAppId(game: string): number | null {
    const match = /^(\d+)\b/.exec((game ?? '').trim());
    return match ? Number(match[1]) : null;
  }

  private upsertAccount(updated: AccountDashboard): void {
    this.accounts.update((list) => {
      const idx = list.findIndex((a) => a.name.toLowerCase() === updated.name.toLowerCase());
      if (idx === -1) {
        return [...list, updated];
      }
      const copy = [...list];
      copy[idx] = updated;
      return copy;
    });
  }
}

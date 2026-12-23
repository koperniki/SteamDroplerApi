import { CommonModule } from '@angular/common';
import { Component, HostListener, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import {
  AccountDashboard,
  AuthTypeOption,
  DetailTab,
  DropConfigItem,
  DropConfigRowDraft,
  DropRecord,
  SortColumn,
  SortDirection
} from './models/dashboard.models';
import { DashboardService } from './services/dashboard.service';

const STATUS_PRIORITY: Record<string, number> = {
  Idle: 1,
  TryDrop: 2,
  CheckingGames: 3,
  LoggingIn: 4,
  Connecting: 5,
  Starting: 6,
  DropOnceAndStop: 7,
  Disconnected: 8,
  Error: 9,
  Disabled: 10
};

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './app.component.html',
  styleUrl: './app.component.css'
})
export class AppComponent implements OnInit, OnDestroy {
  readonly dashboard = inject(DashboardService);

  readonly searchQuery = signal<string>('');
  readonly sortColumn = signal<SortColumn>('name');
  readonly sortDirection = signal<SortDirection>('asc');
  readonly expandedAccount = signal<string | null>(null);
  readonly activeTab = signal<DetailTab>('drops');

  readonly appIdsInput = signal<string>('');
  readonly packageIdInput = signal<string>('');
  readonly actionBusy = signal<boolean>(false);
  readonly actionMessage = signal<{ type: 'ok' | 'err'; text: string } | null>(null);

  readonly dropConfigRows = signal<DropConfigRowDraft[]>([]);
  readonly dropConfigGameNames = signal<Record<string, string>>({});
  readonly dropConfigDefaultCooldown = signal<number>(30);
  readonly dropConfigLoading = signal<boolean>(false);
  readonly dropConfigSaving = signal<boolean>(false);
  readonly dropConfigMessage = signal<{ type: 'ok' | 'err'; text: string } | null>(null);

  readonly showAddBotModal = signal<boolean>(false);
  readonly newBotName = signal<string>('');
  readonly newBotPassword = signal<string>('');
  readonly showNewBotPassword = signal<boolean>(false);
  readonly newBotAuthType = signal<AuthTypeOption>('WithSecretKey');
  readonly newBotSharedSecret = signal<string>('');
  readonly newBotIdleEnable = signal<boolean>(true);
  readonly addBotBusy = signal<boolean>(false);
  readonly addBotError = signal<string | null>(null);

  readonly filteredAndSortedAccounts = computed(() => {
    const query = this.searchQuery().trim().toLowerCase();
    const col = this.sortColumn();
    const dir = this.sortDirection() === 'asc' ? 1 : -1;

    const list = this.dashboard.accounts().filter((acc) => {
      if (!query) {
        return true;
      }
      return (
        acc.name.toLowerCase().includes(query) ||
        (acc.steamId ?? '').toLowerCase().includes(query) ||
        acc.status.toLowerCase().includes(query) ||
        (acc.error ?? '').toLowerCase().includes(query) ||
        (acc.lastDrop?.itemName ?? '').toLowerCase().includes(query) ||
        (acc.lastDrop?.rarity ?? '').toLowerCase().includes(query)
      );
    });

    return [...list].sort((a, b) => this.compareAccounts(a, b, col) * dir);
  });

  ngOnInit(): void {
    void this.dashboard.init();
  }

  ngOnDestroy(): void {
    const expanded = this.expandedAccount();
    if (expanded) {
      void this.dashboard.unsubscribeAccountLogs(expanded);
    }
  }

  @HostListener('document:keydown.escape')
  onEscapeKey(): void {
    if (this.showAddBotModal() && !this.addBotBusy()) {
      this.closeAddBotModal();
    }
  }

  openAddBotModal(): void {
    this.newBotName.set('');
    this.newBotPassword.set('');
    this.showNewBotPassword.set(false);
    this.newBotAuthType.set('WithSecretKey');
    this.newBotSharedSecret.set('');
    this.newBotIdleEnable.set(true);
    this.addBotError.set(null);
    this.showAddBotModal.set(true);
  }

  closeAddBotModal(): void {
    if (this.addBotBusy()) {
      return;
    }
    this.showAddBotModal.set(false);
    this.addBotError.set(null);
  }

  async onCreateBot(): Promise<void> {
    const name = this.newBotName().trim();
    const password = this.newBotPassword();
    const authType = this.newBotAuthType();
    const sharedSecret = this.newBotSharedSecret().trim();
    const idleEnable = this.newBotIdleEnable();

    if (!name) {
      this.addBotError.set('Укажите логин Steam.');
      return;
    }

    if (/[\\/:*?"<>|]/.test(name) || name.includes('..') || name.startsWith('.') || name.endsWith('.')) {
      this.addBotError.set('Логин содержит недопустимые символы для имени файла конфига.');
      return;
    }

    if (!password) {
      this.addBotError.set('Укажите пароль от аккаунта Steam.');
      return;
    }

    if (authType === 'WithSecretKey' && !sharedSecret) {
      this.addBotError.set('Для режима WithSecretKey необходимо указать SharedSecret.');
      return;
    }

    this.addBotBusy.set(true);
    this.addBotError.set(null);
    try {
      await this.dashboard.createAccount({
        name,
        password,
        authType,
        sharedSecret: authType === 'WithSecretKey' ? sharedSecret : null,
        idleEnable
      });
      this.showAddBotModal.set(false);
    } catch (err: unknown) {
      this.addBotError.set(this.extractError(err));
    } finally {
      this.addBotBusy.set(false);
    }
  }

  toggleSort(column: SortColumn): void {
    if (this.sortColumn() === column) {
      this.sortDirection.update((d) => (d === 'asc' ? 'desc' : 'asc'));
    } else {
      this.sortColumn.set(column);
      this.sortDirection.set('asc');
    }
  }

  sortIndicator(column: SortColumn): string {
    if (this.sortColumn() !== column) {
      return '';
    }
    return this.sortDirection() === 'asc' ? '↑' : '↓';
  }

  async toggleExpand(accountName: string): Promise<void> {
    const current = this.expandedAccount();
    if (current === accountName) {
      this.expandedAccount.set(null);
      await this.dashboard.unsubscribeAccountLogs(accountName);
      return;
    }

    if (current) {
      await this.dashboard.unsubscribeAccountLogs(current);
    }

    this.expandedAccount.set(accountName);
    this.activeTab.set('drops');
    this.actionMessage.set(null);
    this.appIdsInput.set('');
    this.packageIdInput.set('');

    await Promise.all([
      this.dashboard.loadAccountDrops(accountName),
      this.dashboard.loadAccountLogs(accountName),
      this.dashboard.subscribeAccountLogs(accountName)
    ]);
  }

  setTab(tab: DetailTab): void {
    this.activeTab.set(tab);
    this.actionMessage.set(null);
    this.dropConfigMessage.set(null);
    if (tab === 'actions') {
      void this.loadDropConfigEditor();
    }
  }

  formatLastDrop(drop: DropRecord | null): string {
    if (!drop) {
      return '—';
    }
    const itemLabel = drop.itemName || drop.itemDef;
    if (drop.timestamp || drop.game || itemLabel) {
      return `${drop.timestamp} - ${drop.game} - ${itemLabel}`;
    }
    return drop.rawLine;
  }

  dropMetaPrefix(drop: DropRecord): string {
    const parts = [drop.timestamp, drop.game].filter((v) => !!v);
    return parts.join(' · ');
  }

  dropItemLabel(drop: DropRecord): string {
    if (drop.itemName) {
      return drop.itemName;
    }
    return drop.itemDef ? `ItemDef ${drop.itemDef}` : drop.rawLine;
  }

  dropItemTitle(drop: DropRecord): string {
    const parts: string[] = [];
    if (drop.itemName) {
      parts.push(drop.itemName);
    }
    if (drop.rarity) {
      parts.push(`Редкость: ${drop.rarity}`);
    }
    if (drop.itemDef) {
      parts.push(`ItemDef: ${drop.itemDef}`);
    }
    if (drop.game) {
      parts.push(drop.game);
    }
    return parts.join(' | ');
  }

  rarityClass(drop: DropRecord | null | undefined): string {
    const tier = (drop?.rarityTier ?? 'unknown').toLowerCase();
    switch (tier) {
      case 'common':
      case 'uncommon':
      case 'rare':
      case 'mythical':
      case 'legendary':
      case 'ancient':
      case 'immortal':
        return `rarity-${tier}`;
      default:
        return 'rarity-unknown';
    }
  }

  private static readonly ICON_CDN_HOSTS = [
    'community.akamai.steamstatic.com',
    'steamcommunity-a.akamaihd.net',
    'community.cloudflare.steamstatic.com',
    'community.fastly.steamstatic.com'
  ];

  onIconError(event: Event): void {
    const img = event.target as HTMLImageElement | null;
    if (!img) {
      return;
    }

    const match = /\/economy\/image\/(.+)$/.exec(img.src);
    if (!match) {
      img.style.display = 'none';
      return;
    }

    const path = match[1];
    const currentIdx = Number(img.dataset['cdnIdx'] ?? '0');
    const currentHost = (() => {
      try {
        return new URL(img.src).host.toLowerCase();
      } catch {
        return '';
      }
    })();

    for (let nextIdx = currentIdx; nextIdx < AppComponent.ICON_CDN_HOSTS.length; nextIdx++) {
      const candidateHost = AppComponent.ICON_CDN_HOSTS[nextIdx];
      if (candidateHost !== currentHost) {
        img.dataset['cdnIdx'] = String(nextIdx + 1);
        img.src = `https://${candidateHost}/economy/image/${path}`;
        return;
      }
    }

    img.style.display = 'none';
  }

  rarityStyle(drop: DropRecord | null | undefined): Record<string, string> {
    if (drop?.rarityColor) {
      return { '--rarity-color': drop.rarityColor };
    }
    return {};
  }

  statusLabel(status: string): string {
    switch (status) {
      case 'Idle':
        return 'Idle';
      case 'Error':
        return 'Error';
      case 'DropOnceAndStop':
        return 'DropOnceAndStop';
      case 'Disabled':
        return 'Disabled';
      case 'Starting':
        return 'Starting';
      case 'Connecting':
        return 'Connecting';
      case 'LoggingIn':
        return 'Login';
      case 'CheckingGames':
        return 'CheckGames';
      case 'TryDrop':
        return 'TryDrop';
      case 'Disconnected':
        return 'Disconnected';
      default:
        return status;
    }
  }

  statusClass(status: string): string {
    switch (status) {
      case 'Idle':
        return 'badge-green';
      case 'Error':
        return 'badge-yellow';
      case 'DropOnceAndStop':
        return 'badge-blue';
      case 'Disabled':
        return 'badge-gray';
      case 'Disconnected':
        return 'badge-muted';
      default:
        return 'badge-progress';
    }
  }

  logLineClass(line: string): string {
    if (line.includes(' ERR]') || line.includes(' FTL]')) {
      return 'log-err';
    }
    if (line.includes(' WRN]')) {
      return 'log-wrn';
    }
    return 'log-inf';
  }

  getDrops(accountName: string): DropRecord[] {
    return this.dashboard.dropsByAccount()[accountName] ?? [];
  }

  getLogs(accountName: string): string[] {
    return this.dashboard.logsByAccount()[accountName] ?? [];
  }

  async onAddApps(accountName: string): Promise<void> {
    const raw = this.appIdsInput().trim();
    const ids = raw
      .split(/[\s,;]+/)
      .map((s) => Number(s))
      .filter((n) => Number.isInteger(n) && n > 0);

    if (ids.length === 0) {
      this.actionMessage.set({ type: 'err', text: 'Укажите корректные AppID (например: 232090 или 232090, 252490).' });
      return;
    }

    this.actionBusy.set(true);
    this.actionMessage.set(null);
    try {
      const res = await this.dashboard.addApps(accountName, ids);
      this.appIdsInput.set('');
      this.actionMessage.set({
        type: 'ok',
        text: res.sentToActiveWorker
          ? `AppID [${ids.join(', ')}] отправлены активному боту.`
          : `AppID [${ids.join(', ')}] добавлены в очередь (применятся при следующем входе).`
      });
    } catch (err: unknown) {
      this.actionMessage.set({ type: 'err', text: `Ошибка добавления AppID: ${this.extractError(err)}` });
    } finally {
      this.actionBusy.set(false);
    }
  }

  async onAddPackage(accountName: string): Promise<void> {
    const pkgId = Number(this.packageIdInput().trim());
    if (!Number.isInteger(pkgId) || pkgId <= 0) {
      this.actionMessage.set({ type: 'err', text: 'Укажите корректный PackageID (число > 0).' });
      return;
    }

    this.actionBusy.set(true);
    this.actionMessage.set(null);
    try {
      const res = await this.dashboard.addPackage(accountName, pkgId);
      this.packageIdInput.set('');
      this.actionMessage.set({
        type: 'ok',
        text: res.sentToActiveWorker
          ? `PackageID ${pkgId} отправлен активному боту.`
          : `PackageID ${pkgId} добавлен в очередь (применится при следующем входе).`
      });
    } catch (err: unknown) {
      this.actionMessage.set({ type: 'err', text: `Ошибка добавления PackageID: ${this.extractError(err)}` });
    } finally {
      this.actionBusy.set(false);
    }
  }

  async onResetAndRelogin(accountName: string): Promise<void> {
    this.actionBusy.set(true);
    this.actionMessage.set(null);
    try {
      await this.dashboard.resetAndRelogin(accountName);
      this.actionMessage.set({
        type: 'ok',
        text: `Файл Accounts/Run/${accountName}.json очищен, бот отправлен на перезаход.`
      });
    } catch (err: unknown) {
      this.actionMessage.set({ type: 'err', text: `Ошибка перезахода: ${this.extractError(err)}` });
    } finally {
      this.actionBusy.set(false);
    }
  }

  async onToggleEnabled(acc: AccountDashboard): Promise<void> {
    const nextEnabled = !acc.idleEnable;
    this.actionBusy.set(true);
    this.actionMessage.set(null);
    try {
      await this.dashboard.setAccountEnabled(acc.name, nextEnabled);
      this.actionMessage.set({
        type: 'ok',
        text: nextEnabled
          ? `Бот ${acc.name} включён и поставлен в очередь запуска.`
          : `Бот ${acc.name} выключен и остановлен.`
      });
    } catch (err: unknown) {
      this.actionMessage.set({ type: 'err', text: `Ошибка переключения бота: ${this.extractError(err)}` });
    } finally {
      this.actionBusy.set(false);
    }
  }

  async loadDropConfigEditor(): Promise<void> {
    this.dropConfigLoading.set(true);
    this.dropConfigMessage.set(null);
    try {
      const resp = await this.dashboard.loadDropConfig();
      this.dropConfigDefaultCooldown.set(resp.defaultCheckItemDropCooldown);
      this.dropConfigGameNames.set(resp.gameNames ?? {});
      this.dropConfigRows.set(
        resp.dropConfig.map((item) => ({
          gameId: String(item.gameId),
          dropItemIds: item.dropItemIds.join(', '),
          checkItemDropCooldown: item.checkItemDropCooldown != null ? String(item.checkItemDropCooldown) : ''
        }))
      );
    } catch (err: unknown) {
      this.dropConfigMessage.set({ type: 'err', text: `Не удалось загрузить конфиг дропа: ${this.extractError(err)}` });
    } finally {
      this.dropConfigLoading.set(false);
    }
  }

  addDropConfigRow(): void {
    this.dropConfigRows.update((rows) => [
      ...rows,
      { gameId: '', dropItemIds: '', checkItemDropCooldown: '' }
    ]);
  }

  removeDropConfigRow(index: number): void {
    this.dropConfigRows.update((rows) => rows.filter((_, i) => i !== index));
  }

  updateDropConfigRow(index: number, field: keyof DropConfigRowDraft, value: string): void {
    this.dropConfigRows.update((rows) =>
      rows.map((row, i) => (i === index ? { ...row, [field]: value } : row))
    );
  }

  getGameName(gameIdRaw: string): string {
    const id = gameIdRaw.trim();
    return this.dropConfigGameNames()[id] ?? '';
  }

  async saveDropConfig(): Promise<void> {
    const rows = this.dropConfigRows();
    const parsed: DropConfigItem[] = [];

    for (let i = 0; i < rows.length; i++) {
      const row = rows[i];
      const gameId = Number(row.gameId.trim());
      if (!Number.isInteger(gameId) || gameId <= 0) {
        this.dropConfigMessage.set({ type: 'err', text: `Строка ${i + 1}: укажите корректный GameId (> 0).` });
        return;
      }

      const dropItemIds = row.dropItemIds
        .split(/[\s,;]+/)
        .map((s) => Number(s))
        .filter((n) => Number.isInteger(n) && n > 0);
      if (dropItemIds.length === 0) {
        this.dropConfigMessage.set({ type: 'err', text: `Строка ${i + 1} (GameId ${gameId}): укажите хотя бы один ItemDefId.` });
        return;
      }

      const cdRaw = row.checkItemDropCooldown.trim();
      let cooldown: number | null = null;
      if (cdRaw !== '') {
        const cdNum = Number(cdRaw);
        if (!Number.isInteger(cdNum) || cdNum <= 0) {
          this.dropConfigMessage.set({ type: 'err', text: `Строка ${i + 1} (GameId ${gameId}): Cooldown должен быть целым числом > 0 или пустым.` });
          return;
        }
        cooldown = cdNum;
      }

      parsed.push({
        gameId,
        dropItemIds,
        checkItemDropCooldown: cooldown
      });
    }

    this.dropConfigSaving.set(true);
    this.dropConfigMessage.set(null);
    try {
      const resp = await this.dashboard.saveDropConfig(parsed);
      this.dropConfigGameNames.set(resp.gameNames ?? {});
      this.dropConfigRows.set(
        resp.dropConfig.map((item) => ({
          gameId: String(item.gameId),
          dropItemIds: item.dropItemIds.join(', '),
          checkItemDropCooldown: item.checkItemDropCooldown != null ? String(item.checkItemDropCooldown) : ''
        }))
      );
      this.dropConfigMessage.set({
        type: 'ok',
        text: `Конфиг дропа сохранён в MainConfig.json (${resp.dropConfig.length} игр) и отправлен активным ботам.`
      });
    } catch (err: unknown) {
      this.dropConfigMessage.set({ type: 'err', text: `Ошибка сохранения конфига дропа: ${this.extractError(err)}` });
    } finally {
      this.dropConfigSaving.set(false);
    }
  }

  private compareAccounts(a: AccountDashboard, b: AccountDashboard, col: SortColumn): number {
    switch (col) {
      case 'steamId':
        return (a.steamId ?? '').localeCompare(b.steamId ?? '', undefined, { numeric: true });
      case 'name':
        return a.name.localeCompare(b.name, undefined, { sensitivity: 'base' });
      case 'status': {
        const pa = STATUS_PRIORITY[a.status] ?? 99;
        const pb = STATUS_PRIORITY[b.status] ?? 99;
        return pa !== pb ? pa - pb : a.status.localeCompare(b.status);
      }
      case 'lastDrop': {
        const ta = a.lastDrop?.timestamp ?? '';
        const tb = b.lastDrop?.timestamp ?? '';
        return ta.localeCompare(tb);
      }
      case 'error':
        return (a.error ?? '').localeCompare(b.error ?? '');
    }
  }

  private extractError(err: unknown): string {
    if (err && typeof err === 'object') {
      const httpErr = err as { error?: unknown; message?: unknown };
      if (typeof httpErr.error === 'string' && httpErr.error.trim()) {
        return httpErr.error;
      }
      if (httpErr.error && typeof httpErr.error === 'object' && 'error' in httpErr.error) {
        return String((httpErr.error as { error: unknown }).error);
      }
      if (httpErr.message) {
        return String(httpErr.message);
      }
    }
    return String(err);
  }
}

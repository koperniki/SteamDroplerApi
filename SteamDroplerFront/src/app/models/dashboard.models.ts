export interface DropRecord {
  timestamp: string;
  game: string;
  itemDef: string;
  rawLine: string;
  appId?: number | null;
  itemName?: string | null;
  rarity?: string | null;
  rarityTier?: string | null;
  rarityColor?: string | null;
  iconUrl?: string | null;
}

export interface SteamItemDescription {
  appId: number;
  itemDefId: string;
  name: string;
  marketHashName?: string | null;
  type?: string | null;
  rarity?: string | null;
  rarityTier: string;
  color?: string | null;
  backgroundColor?: string | null;
  iconUrl?: string | null;
  updatedAtUtc: string;
}

export interface AccountDashboard {
  name: string;
  steamId: string | null;
  status: string;
  idleEnable: boolean;
  lastDrop: DropRecord | null;
  dropCount: number;
  error: string | null;
  ownedApps: number[];
  notOwnedApps: number[];
}

export interface DashboardSummary {
  totalBots: number;
  idleBots: number;
  activeBots: number;
  errorBots: number;
  completedBots: number;
  disabledBots: number;
  totalDrops: number;
  accounts: AccountDashboard[];
}

export interface DropConfigItem {
  gameId: number;
  dropItemIds: number[];
  checkItemDropCooldown: number | null;
}

export interface DropConfigResponse {
  dropConfig: DropConfigItem[];
  defaultCheckItemDropCooldown: number;
  gameNames: Record<string, string>;
}

export interface DropConfigRowDraft {
  gameId: string;
  dropItemIds: string;
  checkItemDropCooldown: string;
}

export type AuthTypeOption = 'WithSecretKey' | 'MaFile' | 'Device' | 'Console';

export interface CreateAccountRequest {
  name: string;
  password: string;
  authType: AuthTypeOption;
  sharedSecret: string | null;
  idleEnable: boolean;
}

export type SortColumn = 'steamId' | 'name' | 'status' | 'lastDrop' | 'error';
export type SortDirection = 'asc' | 'desc';
export type DetailTab = 'drops' | 'console' | 'actions';

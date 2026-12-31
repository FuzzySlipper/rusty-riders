import type { HotbarFacts } from './worlds/worlds-hotbar.js';
import type { LoadingFacts } from './worlds/worlds-loading.js';
import type { PackFacts } from './worlds/worlds-pack.js';

export interface HudTrack {
  readonly name: string;
  readonly value: number;
  readonly max: number;
}

export interface HudEffect {
  readonly mark: string;
  readonly text: string;
}

export interface HudHand {
  readonly name: string;
  readonly icon: string;
  readonly loaded: number;
  readonly size: number;
  readonly acting: boolean;
}

export interface HudHotbarSlot {
  readonly slot: number;
  readonly name: string;
  readonly icon: string;
  readonly count: number;
  readonly active: boolean;
  readonly kind: string;
}

export interface SheetAttribute {
  readonly name: string;
  readonly value: number;
}

export interface SheetDerived {
  readonly name: string;
  readonly value: number;
  readonly detail: string;
}

export interface SheetResistance {
  readonly name: string;
  readonly icon: string;
  readonly value: number;
}

export interface SheetFacts {
  readonly attributes: readonly SheetAttribute[];
  readonly derived: readonly SheetDerived[];
  readonly resistances: readonly SheetResistance[];
}

export interface MenuFacts {
  readonly open: boolean;
  readonly resumable: boolean;
  readonly scene: string;
  readonly armRig: string;
  readonly armRigs: readonly string[];
  readonly canQuit: boolean;
}

/** One projection published by `Ui/Hud.cs` (stream `rusty-riders`, contract `rusty.riders.hud`). */
export interface RidersFacts {
  readonly titleFont: string;
  readonly status: string;
  readonly problems: string;
  readonly exhibit: string;
  readonly position: string;
  readonly time: string;
  readonly held: boolean;
  readonly worldTime: string;
  readonly health: number;
  readonly healthMax: number;
  readonly tracks: readonly HudTrack[];
  readonly effects: readonly HudEffect[];
  readonly hand: HudHand;
  readonly action: string;
  readonly actionProgress: number;
  readonly notice: string;
  readonly prompt: string;
  readonly chase: string;
  readonly hostiles: string;
  readonly depth: string;
  readonly bank: string;
  readonly haul: string;
  readonly ready: string;
  readonly readyIcon: string;
  readonly summary: string;
  readonly hotbarStrip: readonly HudHotbarSlot[];
  readonly pack: PackFacts | null;
  readonly filling: HotbarFacts | null;
  readonly loading: LoadingFacts | null;
  readonly sheet: SheetFacts;
  readonly screen: string;
  readonly menu: MenuFacts;
}

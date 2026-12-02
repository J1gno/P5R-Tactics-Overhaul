# Tactics Overhaul (v1.0.0)

**Tactics Overhaul** is a clean-room, ground-up party combat AI overhaul for **Persona 5 Royal (PC / Reloaded-II)**, engineered specifically around Persona 5 Royal's native FlowScript battle engine (`BATTLE/SCRIPT/PLAYERAI.BF`).

## What It Does
Tactics Overhaul replaces Persona 5 Royal's stock ally AI with a 4-phase **Situation / Capability / Utility Tactical Engine** designed natively for P5R's combat mechanics:

1. **Dynamic Capability Scanning** — Rather than stereotyping party members by fixed character IDs, each ally inspects their actual usable skills every turn (including Persona 5 Royal's 3rd-Semester unique skills and Will Seed ring accessories).
2. **Party Threat Tiering (Safe / Caution / Danger / Critical)** — Continuously evaluates fallen allies, Joker's HP, party-wide HP pressure, incapacitating ailments, and boss buff/debuff swings so allies respond proactively without wasting turns.
3. **Weighted Baton Pass Evaluation** — Scores every eligible Baton Pass recipient in a single pass for emergency revives, critical healing, barrier-verified weakness knockdowns, Technical follow-ups (including *Knowing the Heart*), primed Charge/Concentrate bursts, and Wild Card flexibility.
4. **Multi-Affinity Safety & Zero-Suicide Fallbacks** — Validates Shock (contact spread), Tetrakarn, Makarakarn, Repel, Drain, Null, Disaster Shadows, and scripted Guard-lockouts across every physical, gun, and elemental action.

## Tactic Orders
| Order | Tactical Role |
| :--- | :--- |
| **Act Freely** | Full-spectrum balanced planner: threat-tiered survival, weighted Baton Pass, Showtimes, weakness/Technical exploitation, deterministic boss buffs/debuffs/dispels, and safe offense. |
| **Full Assault** | High-tempo damage planner: prioritizes knockdowns, Technicals, Showtimes, barrier breaks, Charge/Concentrate burst cycles, and heavy Royal finishers while keeping emergency Joker survival active. |
| **Conserve SP** | Zero-SP-first planner: relies on free Gun knockdowns, Gun Technicals, HP-cost physical skills (at safe HP floors), Showtimes, and safe melee/gun attacks while reserving SP strictly for emergency revives and Joker survival. |
| **Heal / Support** | Proactive sustain planner: prioritizes revives, earlier healing thresholds, ailment curing, defensive buffs/debuffs, dispels, boss-safe barriers, and team Charge/Concentrate setup before contributing safe offense during downtime. |

## P5R Encounter & Mechanic Support
- **Royal Unique Skills & Will Seed Accessories:** Explicitly supports *Laevateinn*, *Masquerade*, *Miracle Rush*, *Rebellion Blade*, *Fighting Spirit*, *High Energy*, *Hyakka Ryouran*, *Checkmate*, *Life Wall*, *Brave Step*, *Holy Benevolence*, *Champion's Cup*, *Bleeding Dry Brush*, *Vault Guardian*, *Wings of Wisdom*, *President's Insight*, *Gambler's Foresight*, *Tyrant's Will*, and *Guiding Tendril*.
- **Boss & Scripted Battle Awareness:** Respects all 7 scripted battle lockouts, Mouse/Forget constraints, *Piggytron* Guard orders, *Execurobo MDL-ED* (preserves Hunger), *Reaper* / *Lavenza* (blocks Karn shields), *Shido* Phase 1 (blocks Tetrakarn), *Lavenza* Phase 2 & Royal *Kaneshiro* Phase 3 bodyguard ailment windows, Disaster Shadows, and Treasure Demons.
- **Technicals & *Knowing the Heart*:** Leverages P5R's live Technical table natively alongside 0-SP Gun Technicals on Frozen, Shocked, Slept, and Dizzy enemies.

## Installation (Reloaded-II)
1. Install **Reloaded-II** and **Persona Essentials (`p5rpc.modloader`)**.
2. Install **Tactics Overhaul** via Reloaded-II and enable it in your Persona 5 Royal mod list.
3. Keep vanilla `BATTLE/SCRIPT/PLAYERAI.BF` unmodified — Reloaded-II loads the override cleanly at runtime.

## Credits
- **Mod Design, Clean-Room FlowScript AI & Original Artwork:** J1gno
- **Tools & Framework:** Atlus Script Tools, Reloaded-II, Persona Essentials (`p5rpc.modloader`)
- **Persona 5 Royal:** Atlus / SEGA

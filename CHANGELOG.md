# Changelog

## 1.0.2
- Debug Logger now creates `TacticsOverhaul_Debug.log` immediately on game startup (or when toggled ON) with session and hook diagnostics instead of waiting for the first AI turn.
- Added diagnostic error and unexpected-packet reporting in the Debug Logger hook so runtime telemetry issues are never silently swallowed.

## 1.0.1
- Added an optional **Debug Logging** toggle in Reloaded-II's **Configure Mod** menu (off by default):
  - Logs every party member's turn-by-turn AI decision (character, active tactic/status, HP/SP, threat tier, encounter flags, decision reason, and chosen skill/action) to the Reloaded-II console.
  - Optional **Save Logs to File** setting appends logs to `TacticsOverhaul_Debug.log` inside the mod folder for easy bug reporting.
  - Changes apply live in-game without restarting Persona 5 Royal.
  - Zero overhead and zero console spam when disabled; `PLAYERAI.BF` remains fully standalone-safe.

## 1.0.0
- Initial clean-room release of **Tactics Overhaul** for Persona 5 Royal (PC / Reloaded-II).
- Complete ground-up party combat AI overhaul built natively for Persona 5 Royal:
  - Dynamic skill awareness across all party members, including 3rd-Semester unique skills and Will Seed ring accessories.
  - Threat-tiered healing, revival, and status curing that adapts to fallen allies, Joker's health, party-wide danger, and boss buffs.
  - Weighted Baton Pass targeting prioritizing emergency revives, critical heals, barrier-safe weakness knockdowns, Technical follow-ups (including *Knowing the Heart*), primed Charge/Concentrate bursts, and Wild Card flexibility.
  - Multi-affinity safety checks preventing allies from attacking into Shock, Tetrakarn, Makarakarn, Repel, Drain, Null, or Disaster Shadow AoE traps, even during scripted Guard lockouts.
  - Distinct, deterministic behavior across all four Tactics orders (*Act Freely*, *Full Assault*, *Conserve SP*, and *Heal / Support*).
  - Full boss and special encounter awareness (*Execurobo*, *Reaper*, *Shido*, *Lavenza* Phases 2 & 3, Royal *Kaneshiro* Phase 3, *Piggytron*, Disaster Shadows, and Treasure Demons).
- Fixes frustrating vanilla Persona 5 Royal party AI bugs:
  - Fixes broken vanilla healing priority and dead Salvation checks.
  - Fixes vanilla's broken Disaster Shadow check so allies never detonate Disaster Shadows with AoE skills, Technicals, or AoE Guns.
  - Stops allies from casting AoE magic or physical skills into mixed waves where an enemy Drains, Repels, Nulls, has Tetrakarn/Makarakarn, or spreads Shock on contact.
  - Fixes vanilla ignoring 3rd-Semester unique skills, Will Seed ring skills, and Critical-hit skills needed for Treasure Demons and *Lavenza* Phase 3.
  - Prevents allies from burning heavy SP spells on a single dying non-boss enemy when a free Melee or Gun attack finishes the fight.

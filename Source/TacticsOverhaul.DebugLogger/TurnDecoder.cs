using System.Text;

namespace TacticsOverhaul.DebugLogger;

/// <summary>
/// Stateful decoder for the 3-packet local FlowScript DBG_PUT turn log protocol:
///   Packet 1 (100,000,000..199,999,999): Header  = 100000000 + charId*1000000 + order*100000 + threat*10000 + boss*1000 + oneMore*100 + lock*10 + disaster
///   Packet 2 (200,000,000..299,999,999): Vitals  = 200000000 + hpPct*100000 + spPct*100 + enemyCount*10 + standingCount
///   Packet 3 (300,000,000..399,999,999): Action  = 300000000 + reason*10000 + val
/// </summary>
public sealed class TurnDecoder
{
    private bool _hasHeader;
    private bool _hasVitals;

    private int _charId;
    private int _order;
    private int _threat;
    private int _isBoss;
    private int _isOneMore;
    private int _battleLock;
    private int _isDisaster;

    private int _hpPct;
    private int _spPct;
    private int _enemyCount;
    private int _standingCount;

    public string? Feed(int rawValue, DateTime? timestamp = null)
    {
        if (rawValue >= 100_000_000 && rawValue < 200_000_000)
        {
            int rem = rawValue - 100_000_000;
            _charId = rem / 1_000_000;
            rem %= 1_000_000;
            _order = rem / 100_000;
            rem %= 100_000;
            _threat = rem / 10_000;
            rem %= 10_000;
            _isBoss = rem / 1_000;
            rem %= 1_000;
            _isOneMore = rem / 100;
            rem %= 100;
            _battleLock = rem / 10;
            _isDisaster = rem % 10;

            _hasHeader = true;
            _hasVitals = false;
            return null;
        }

        if (rawValue >= 200_000_000 && rawValue < 300_000_000)
        {
            if (!_hasHeader)
                return null;

            int rem = rawValue - 200_000_000;
            _hpPct = rem / 100_000;
            rem %= 100_000;
            _spPct = rem / 100;
            rem %= 100;
            _enemyCount = rem / 10;
            _standingCount = rem % 10;

            _hasVitals = true;
            return null;
        }

        if (rawValue >= 300_000_000 && rawValue < 400_000_000)
        {
            if (!_hasHeader || !_hasVitals)
                return null;

            int rem = rawValue - 300_000_000;
            int reason = rem / 10_000;
            int val = rem % 10_000;

            _hasHeader = false;
            _hasVitals = false;

            return FormatTurn(timestamp ?? DateTime.Now, reason, val);
        }

        return null;
    }

    private string FormatTurn(DateTime now, int reason, int val)
    {
        var sb = new StringBuilder(160);
        sb.Append("[TacticsOverhaul] ");
        sb.Append(now.ToString("HH:mm:ss"));
        sb.Append(" | ");
        sb.Append(GetCharacterName(_charId));
        sb.Append(" (");
        sb.Append(GetOrderName(_order));
        sb.Append(") | HP ");
        sb.Append(_hpPct);
        sb.Append("% SP ");
        sb.Append(_spPct);
        sb.Append("% | Threat=");
        sb.Append(GetThreatName(_threat));

        if (_isBoss == 1)
            sb.Append(" | Boss");
        if (_isOneMore == 1)
            sb.Append(" | 1-More");
        if (_isDisaster == 1)
            sb.Append(" | Disaster");
        if (_battleLock > 0)
        {
            sb.Append(" | Lock=");
            sb.Append(GetLockName(_battleLock));
        }

        sb.Append(" | Foes ");
        sb.Append(_standingCount);
        sb.Append('/');
        sb.Append(_enemyCount);
        sb.Append(" -> ");
        sb.Append(FormatDecision(reason, val));
        return sb.ToString();
    }

    public static string GetCharacterName(int charId) => charId switch
    {
        1 => "Joker",
        2 => "Ryuji",
        3 => "Morgana",
        4 => "Ann",
        5 => "Yusuke",
        6 => "Makoto",
        7 => "Haru",
        8 => "Futaba",
        9 => "Akechi",
        10 => "Sumire",
        _ => $"Char#{charId}"
    };

    public static string GetOrderName(int order) => order switch
    {
        0 => "Act Freely",
        1 => "Full Assault",
        2 => "Conserve SP",
        3 => "Heal / Support",
        4 => "Mouse",
        5 => "Forget",
        6 => "Scripted",
        _ => $"Order#{order}"
    };

    public static string GetThreatName(int threat) => threat switch
    {
        0 => "Safe",
        1 => "Caution",
        2 => "Danger",
        3 => "Critical",
        _ => $"T{threat}"
    };

    public static string GetLockName(int lockId) => lockId switch
    {
        1 => "NoPhys/Gun",
        2 => "NoMagic",
        3 => "NoSupport",
        4 => "NoHeal",
        5 => "NoGuard",
        6 => "NoBatonPass",
        7 => "NoAilment/Rez",
        _ => $"Lock#{lockId}"
    };

    public static string FormatSkill(int skillId)
    {
        if (SkillNames.TryGet(skillId, out string name))
            return $"{name} (#{skillId})";
        return $"Skill #{skillId}";
    }

    public static string FormatFreeAttack(int subType) => subType switch
    {
        1 => "0-SP Gun Kill Finisher",
        2 => "0-SP Treasure Demon Gun",
        3 => "0-SP Safe Melee",
        4 => "0-SP Safe Gun",
        _ => $"Free Attack ({subType})"
    };

    public static string FormatDecision(int reason, int val) => reason switch
    {
        1 => "Boss Guard Order",
        2 => "Scripted Fixed Action",
        3 => val switch
        {
            1 => "Mouse Status: Guard",
            2 => "Mouse Status: Safe Melee",
            3 => "Mouse Status: Last-Resort Non-Reflect Melee",
            _ => "Mouse Status"
        },
        4 => $"Baton Pass -> {GetCharacterName(val)}",
        5 => "Showtime",
        6 => $"Guiding Tendril: {FormatSkill(val)}",
        7 => val == 0 ? "Emergency Revive (Engine Native)" : $"Emergency Revive: {FormatSkill(val)}",
        8 => $"Party Healing: {FormatSkill(val)}",
        9 => $"Status Cure: {FormatSkill(val)}",
        10 => "Gun Weakness Knockdown (0 SP)",
        11 => $"Weakness Knockdown: {FormatSkill(val)}",
        12 => "Gun Technical (0 SP)",
        13 => "Technical Exploit (Engine Native)",
        14 => $"Dispel / Barrier Break: {FormatSkill(val)}",
        15 => $"Charge / Concentrate: {FormatSkill(val)}",
        16 => $"Support / Buff / Debuff: {FormatSkill(val)}",
        17 => $"Elemental Break: {FormatSkill(val)}",
        18 => "Ailment Play (Engine Native)",
        19 => $"Critical Hit Play: {FormatSkill(val)}",
        20 => $"Low-HP Trash Finisher: {FormatFreeAttack(val)}",
        21 => val switch
        {
            9001 => "Best Offense: AoE Phys Macro",
            9002 => "Best Offense: ST Phys Macro",
            9003 => "Best Offense: ST Magic Macro",
            _ => $"Best Offense: {FormatSkill(val)}"
        },
        22 => val == 9010 ? "Affinity Probe: 0-SP Gun" : $"Affinity Probe: {FormatSkill(val)}",
        23 => $"Free Attack: {FormatFreeAttack(val)}",
        24 => val switch
        {
            9020 => "Safe Fallback: Guard",
            9021 => "Safe Fallback: Last-Resort Safe Melee",
            9022 => "Safe Fallback: Last-Resort Non-Reflect Melee",
            _ => $"Safe Fallback: {FormatSkill(val)}"
        },
        _ => $"Action (Reason={reason}, Val={val})"
    };
}

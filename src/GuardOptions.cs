using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;

namespace Fiefdom;

/// <summary>
/// Town squads' own squad AI options (guards, residents and merchants): townspeople do not sit on private chairs when idle, go to bed in
/// other squads' beds when injured, or ditch what they carry into general storage, whatever the player's AI tab says; they keep feeding
/// animals, sharing food, and healing, helping and rescuing allies. A squad given options keeps them in the save, so this runs once per town
/// squad: when it is made, and for squads from older saves the first time they are seen.
/// </summary>
static class GuardOptions
{
    /// <summary>
    /// The game's <see cref="SquadAi"/> flags guards and merchants keep: Heal, Help, Rescue, Share, and Feed.
    /// Left out: Ditch, Sleep, Sit, ShootFirst, HealNeutrals, and HealAll.
    /// </summary>
    const SquadAi Kept = SquadAi.Heal | SquadAi.Help | SquadAi.Rescue | SquadAi.Share | SquadAi.Feed;

    /// <summary>
    /// The game's <see cref="SquadAi"/> flags residents keep: <see cref="SquadAi.Ditch"/> plus <see cref="Kept"/>, so workers empty leftover crops,
    /// ore, water and extra food into town stock instead of filling their inventory. Active traders, porters and jailors keep their cargo via
    /// <see cref="Meitou.Simulation.Items.IDitchItemFilter"/>.
    /// </summary>
    const SquadAi ResidentKept = SquadAi.Ditch | Kept;

    /// <summary>
    /// Whether this game has per-squad options (always true on MeitouClient 0.27.0+).
    /// </summary>
    public static bool Available => true;

    /// <summary>
    /// Whether a squad needs its options set or updated to match <paramref name="allowDitch"/>.
    /// </summary>
    public static bool NeedsUpdate(Squad squad, bool allowDitch)
    {
        SquadAi want = allowDitch ? ResidentKept : Kept;
        return squad.OwnOptions != want;
    }

    /// <summary>
    /// The command giving <paramref name="squad"/> its town squad options, owned by <paramref name="owner"/>.
    /// </summary>
    public static SimCommand Command(int squad, string owner, long tick, bool allowDitch)
    {
        SquadAi flags = allowDitch ? ResidentKept : Kept;
        return new SetSquadOptions(squad, flags, owner) { Tick = tick };
    }
}

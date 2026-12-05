using System.Linq;
using GameServer.Data;
using GameServer.StaticDB;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Unlock every approved perk on all battleframes", "unlockperks", "unlockperks", "unlock_perks")]
public class UnlockPerksServerCommand : ServerCommand
{
    private const byte ApprovedState = 1;

    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        if (context.SourcePlayer?.Unlocks is not { } unlocks)
        {
            SourceFeedback("Need a character to unlock perks for", context);
            return;
        }

        var perks = SDBInterface.GetAllPerkModules()
            .Where(perk => SDBInterface.GetRootItem(perk.Id)?.ApprovalState == ApprovedState)
            .ToList();
        var certificates = perks
            .SelectMany(perk => SDBInterface.GetItemCertificateRequirements(perk.Id))
            .Select(certificate => (uint)certificate)
            .Distinct()
            .Where(certificate => !unlocks.Has(UnlockTypes.Certificate, certificate))
            .ToList();

        foreach (var certificate in certificates)
        {
            unlocks.Grant(UnlockTypes.Certificate, certificate);
        }

        unlocks.SendFullUnlocks();
        SourceFeedback($"Granted {certificates.Count} certificates for {perks.Count} approved perks", context);
    }
}

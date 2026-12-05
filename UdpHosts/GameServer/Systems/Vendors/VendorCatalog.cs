using System;
using System.Collections.Generic;
using System.Linq;
using AeroMessages.GSS.Generic;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbitems;
using Serilog;

namespace GameServer.Systems.Vendors;

public readonly record struct VendorOffer(ulong ProductGuid, ulong PriceGuid, uint VendorId, uint ItemSdbId, uint CurrencySdbId, uint Amount);

public static class VendorCatalog
{
    public const uint CreditsSdbId = 30101;

    private const byte GearLevel = 45;
    private const byte EpicQuality = 4;
    private const uint EpicPrice = 300;
    private const byte WeaponType = 1;
    private const byte AbilityType = 4;
    private const byte ModuleType = 21;
    private const byte Mk9TierId = 116;
    private const uint ModulePrice = 300;
    private const uint AuxWeaponModuleType = 138;
    private const byte FrameModuleType = 10;
    private const ushort AccordFactionId = 1;
    private const ushort OmnidyneFactionId = 10;
    private const ushort KisutonFactionId = 11;
    private const ushort AstrekFactionId = 12;
    private const ushort GearTitleId = 17;
    private const ushort ModuleTitleId = 421;
    private const ushort MiscTitleId = 420;
    private const byte ApprovedState = 1;
    private const int MaxProducts = 255;
    private const int ProductGuidShift = 16;
    private const ulong PriceGuidBit = 0x8000;

    private static readonly ILogger Logger = Log.ForContext(typeof(VendorCatalog));

    private static readonly ushort[] BiotechCerts = [738, 739, 740];
    private static readonly ushort[] EngineerCerts = [735, 736, 737];
    private static readonly ushort[] ReconCerts = [744, 745, 746];
    private static readonly ushort[] AssaultCerts = [732, 733, 734];
    private static readonly ushort[] DreadnaughtCerts = [741, 742, 743];

    private static readonly HashSet<uint> MiscItems = [142506, 142568, 142429, 142472, 144038, 144039, 144040, 144041, 144042, 144053];

    private static readonly HashSet<uint> GearPieceModuleTypes = [139, 140, 141, 142, 143, 145];

    private static readonly Dictionary<uint, (string Title, ushort TitleId, Func<RootItem, bool> Sells, uint Price)> Vendors = new()
    {
        { 87, ("Biotech Weapons", GearTitleId, ClassGear(BiotechCerts, WeaponType), EpicPrice) },
        { 93, ("Biotech Abilities", GearTitleId, ClassGear(BiotechCerts, AbilityType), EpicPrice) },
        { 88, ("Engineer Weapons", GearTitleId, ClassGear(EngineerCerts, WeaponType), EpicPrice) },
        { 92, ("Engineer Abilities", GearTitleId, ClassGear(EngineerCerts, AbilityType), EpicPrice) },
        { 89, ("Recon Weapons", GearTitleId, ClassGear(ReconCerts, WeaponType), EpicPrice) },
        { 94, ("Recon Abilities", GearTitleId, ClassGear(ReconCerts, AbilityType), EpicPrice) },
        { 90, ("Assault Weapons", GearTitleId, ClassGear(AssaultCerts, WeaponType), EpicPrice) },
        { 96, ("Assault Abilities", GearTitleId, ClassGear(AssaultCerts, AbilityType), EpicPrice) },
        { 91, ("Dreadnaught Weapons", GearTitleId, ClassGear(DreadnaughtCerts, WeaponType), EpicPrice) },
        { 95, ("Dreadnaught Abilities", GearTitleId, ClassGear(DreadnaughtCerts, AbilityType), EpicPrice) },
        { 98, ("Secondary & Auxiliary Weapons", GearTitleId, SecondaryOrAuxWeapon, EpicPrice) },
        { 97, ("Misc Weapons", MiscTitleId, item => MiscItems.Contains(item.SdbId), EpicPrice) },
        { 85, ("Mk9 Modules", ModuleTitleId, PlayerModule(Mk9TierId), ModulePrice) },
        { 110, ("Accord Gear", GearTitleId, FactionGear(AccordFactionId), EpicPrice) },
        { 111, ("Omnidyne-M Gear", GearTitleId, FactionGear(OmnidyneFactionId), EpicPrice) },
        { 112, ("Kisuton Gear", GearTitleId, FactionGear(KisutonFactionId), EpicPrice) },
        { 113, ("Astrek Gear", GearTitleId, FactionGear(AstrekFactionId), EpicPrice) },
    };

    private static Dictionary<uint, List<VendorOffer>> _offers;
    private static Dictionary<ulong, VendorOffer> _byProduct;

    public static IEnumerable<uint> VendorIds => Vendors.Keys;

    public static bool TryGetTitle(uint vendorId, out string title, out ushort titleId)
    {
        var found = Vendors.TryGetValue(vendorId, out var vendor);
        title = vendor.Title;
        titleId = vendor.TitleId;
        return found;
    }

    public static bool TryGetOffers(uint vendorId, out List<VendorOffer> offers)
    {
        EnsureBuilt();
        return _offers.TryGetValue(vendorId, out offers);
    }

    public static bool TryGetOffer(ulong productGuid, out VendorOffer offer)
    {
        EnsureBuilt();
        return _byProduct.TryGetValue(productGuid, out offer);
    }

    public static VendorProductsResponse BuildResponse(uint vendorId)
    {
        if (!TryGetOffers(vendorId, out var offers))
        {
            return null;
        }

        return new VendorProductsResponse
        {
            VendorId = vendorId,
            Id = vendorId,
            RemoteId = vendorId,
            Title = Vendors[vendorId].Title,
            FactionId = 1,
            FactionDiscounts = [],
            Products = offers.Select(offer => new VendorProduct
            {
                GUID = offer.ProductGuid,
                SdbId = offer.ItemSdbId,
                Quantity = 1,
                Duration = 0,
                Prices = [new VendorProductPrice { GUID = offer.PriceGuid, CurrencyType = "resource", CurrencyRemoteId = offer.CurrencySdbId, Amount = offer.Amount }],
                Restrictions = [],
                Priority = 0,
            }).ToArray(),
        };
    }

    private static Func<RootItem, bool> ClassGear(ushort[] certs, byte itemType)
        => item => item.RequiredLevel == GearLevel
                   && item.Type == itemType
                   && item.ApprovalState == ApprovedState
                   && item.ModuleTable != 0
                   && item.Quality == EpicQuality
                   && certs.Contains(item.ClassCertId)
                   && !MiscItems.Contains(item.SdbId);

    private static Func<RootItem, bool> FactionGear(ushort factionId)
        => item => item.RequiredLevel == GearLevel
                   && item.Type == FrameModuleType
                   && item.ApprovalState == ApprovedState
                   && item.ModuleTable != 0
                   && item.Quality == EpicQuality
                   && item.FactionId == factionId
                   && SDBInterface.GetAbilityModule(item.SdbId) is { } module
                   && GearPieceModuleTypes.Contains(module.ModuleType);

    private static bool SecondaryOrAuxWeapon(RootItem item)
        => item.RequiredLevel == GearLevel
           && item.ApprovalState == ApprovedState
           && item.ModuleTable != 0
           && item.Quality == EpicQuality
           && ((item.Type == WeaponType && item.ClassCertId == 0)
               || (item.Type == AbilityType && SDBInterface.GetAbilityModule(item.SdbId) is { ModuleType: AuxWeaponModuleType }));

    private static Func<RootItem, bool> PlayerModule(byte tierId)
        => item => item.Type == ModuleType
                   && item.TierId == tierId
                   && item.ApprovalState == ApprovedState
                   && SDBInterface.GetItemModule(item.SdbId) is { IsPlayerUsable: 1 };

    private static void EnsureBuilt()
    {
        if (_offers != null)
        {
            return;
        }

        var offers = new Dictionary<uint, List<VendorOffer>>();
        var byProduct = new Dictionary<ulong, VendorOffer>();
        var items = SDBInterface.GetAllRootItems()
            .OrderBy(item => item.Type)
            .ThenBy(item => item.ClassCertId)
            .ThenBy(item => item.ItemSubtype)
            .ThenBy(item => item.SdbId)
            .ToList();

        foreach (var (vendorId, (title, _, sells, price)) in Vendors)
        {
            var list = new List<VendorOffer>();
            foreach (var item in items.Where(sells))
            {
                var productGuid = ((ulong)vendorId << ProductGuidShift) | (uint)list.Count;
                var offer = new VendorOffer(productGuid, productGuid | PriceGuidBit, vendorId, item.SdbId, CreditsSdbId, price);
                list.Add(offer);
                byProduct[productGuid] = offer;
            }

            if (list.Count > MaxProducts)
            {
                Logger.Warning("Vendor {VendorId} ({Title}) has {Count} products, keeping the first {Max}", vendorId, title, list.Count, MaxProducts);
                foreach (var dropped in list.Skip(MaxProducts))
                {
                    byProduct.Remove(dropped.ProductGuid);
                }

                list = list.Take(MaxProducts).ToList();
            }

            Logger.Information("Vendor {VendorId} ({Title}): {Count} products", vendorId, title, list.Count);
            offers[vendorId] = list;
        }

        _byProduct = byProduct;
        _offers = offers;
    }
}

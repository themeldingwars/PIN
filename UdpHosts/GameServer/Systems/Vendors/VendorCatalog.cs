using System.Collections.Generic;
using System.Linq;
using AeroMessages.GSS.Generic;
using GameServer.StaticDB;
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

    private static readonly Dictionary<uint, (string Title, ushort[] ClassCerts, byte ItemType)> Vendors = new()
    {
        { 87, ("Biotech Weapons", BiotechCerts, WeaponType) },
        { 93, ("Biotech Abilities", BiotechCerts, AbilityType) },
        { 88, ("Engineer Weapons", EngineerCerts, WeaponType) },
        { 92, ("Engineer Abilities", EngineerCerts, AbilityType) },
        { 89, ("Recon Weapons", ReconCerts, WeaponType) },
        { 94, ("Recon Abilities", ReconCerts, AbilityType) },
        { 90, ("Assault Weapons", AssaultCerts, WeaponType) },
        { 96, ("Assault Abilities", AssaultCerts, AbilityType) },
        { 91, ("Dreadnaught Weapons", DreadnaughtCerts, WeaponType) },
        { 95, ("Dreadnaught Abilities", DreadnaughtCerts, AbilityType) },
    };

    private static Dictionary<uint, List<VendorOffer>> _offers;
    private static Dictionary<ulong, VendorOffer> _byProduct;

    public static IEnumerable<uint> VendorIds => Vendors.Keys;

    public static bool TryGetTitle(uint vendorId, out string title)
    {
        title = Vendors.TryGetValue(vendorId, out var vendor) ? vendor.Title : null;
        return title != null;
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

    private static void EnsureBuilt()
    {
        if (_offers != null)
        {
            return;
        }

        var offers = new Dictionary<uint, List<VendorOffer>>();
        var byProduct = new Dictionary<ulong, VendorOffer>();
        var items = SDBInterface.GetAllRootItems()
            .Where(item => item.RequiredLevel == GearLevel
                           && (item.Type == WeaponType || item.Type == AbilityType)
                           && item.ApprovalState == ApprovedState
                           && item.ModuleTable != 0
                           && item.Quality == EpicQuality)
            .OrderBy(item => item.ClassCertId)
            .ThenBy(item => item.ItemSubtype)
            .ThenBy(item => item.SdbId)
            .ToList();

        foreach (var (vendorId, (title, certs, itemType)) in Vendors)
        {
            var list = new List<VendorOffer>();
            foreach (var item in items.Where(item => item.Type == itemType && certs.Contains(item.ClassCertId)))
            {
                var productGuid = ((ulong)vendorId << ProductGuidShift) | (uint)list.Count;
                var offer = new VendorOffer(productGuid, productGuid | PriceGuidBit, vendorId, item.SdbId, CreditsSdbId, EpicPrice);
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

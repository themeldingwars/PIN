using DotRecast.Detour;

namespace Shared.Collision.Navigation;

public static class NavMeshBorderLinks
{
    public static int MakeDisjoint(DtMeshTile tile)
    {
        if (tile?.data?.header == null || tile.links == null)
        {
            return 0;
        }

        int changed = 0;
        Span<int> onEdge = stackalloc int[16];
        for (int p = 0; p < tile.data.header.polyCount; p++)
        {
            var poly = tile.data.polys[p];
            if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
            {
                continue;
            }

            for (int edge = 0; edge < poly.vertCount; edge++)
            {
                if ((poly.neis[edge] & DtDetour.DT_EXT_LINK) == 0)
                {
                    continue;
                }

                int count = 0;
                for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK && count < onEdge.Length; link = tile.links[link].next)
                {
                    if (tile.links[link].edge == edge && tile.links[link].refs != 0)
                    {
                        onEdge[count++] = link;
                    }
                }

                if (count < 2)
                {
                    continue;
                }

                for (int i = 1; i < count; i++)
                {
                    int moving = onEdge[i];
                    int j = i - 1;
                    while (j >= 0 && Before(tile.links[moving], tile.links[onEdge[j]]))
                    {
                        onEdge[j + 1] = onEdge[j];
                        j--;
                    }

                    onEdge[j + 1] = moving;
                }

                int covered = tile.links[onEdge[0]].bmax;
                for (int i = 1; i < count; i++)
                {
                    var link = tile.links[onEdge[i]];
                    if (link.bmin < covered)
                    {
                        link.bmin = (byte)Math.Min(covered, 255);
                        link.bmax = Math.Max(link.bmax, link.bmin);
                        changed++;
                    }

                    covered = Math.Max(covered, link.bmax);
                }
            }
        }

        return changed;
    }

    private static bool Before(DtLink a, DtLink b)
    {
        return a.bmin != b.bmin ? a.bmin < b.bmin : a.bmax > b.bmax;
    }
}

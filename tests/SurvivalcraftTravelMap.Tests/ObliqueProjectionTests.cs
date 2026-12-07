using SurvivalcraftTravelMap.Map;
using Xunit;

namespace SurvivalcraftTravelMap.Tests;

public sealed class ObliqueProjectionTests
{
    private static readonly Rgba32 Grass = new(60, 120, 40, 255);

    private static MapTerrainPixel Column(int height) =>
        new(Grass, TerrainHeightShading.Neutral, default, new MapRelief(MapRelief.EncodeHeight(height), 255, 255, 0, 0, 2));

    private static (ObliqueProjection.Face Face, int Z)[] Sweep(Func<int, MapTerrainPixel?> columnAt, double start, int count)
    {
        var result = new (ObliqueProjection.Face, int)[count];
        ObliqueProjection.SweepColumn(
            0,
            start,
            1,
            count,
            (int _, int z, out MapTerrainPixel pixel) =>
            {
                var found = columnAt(z);
                pixel = found.GetValueOrDefault();
                return found.HasValue;
            },
            (index, face, z, _) => result[index] = (face, z));
        return result;
    }

    [Fact]
    public void A_fine_sweep_gives_each_quarter_of_a_block_its_place_on_the_face()
    {
        // A 3-block step at z = 4 on ground at the reference height, swept a quarter block a cell.
        var cells = new (ObliqueProjection.Face Face, int Z, float Offset)[40];
        ObliqueProjection.SweepColumnFine(
            0,
            0,
            0.25,
            cells.Length,
            (int _, int z, out MapTerrainPixel pixel) =>
            {
                pixel = Column(z >= 4 ? ObliqueProjection.ReferenceHeight + 2 : ObliqueProjection.ReferenceHeight - 1);
                return true;
            },
            (int index, ObliqueProjection.Face face, int z, in MapTerrainPixel _, float offset) => cells[index] = (face, z, offset));

        // Flat ground: four cells to a block, a quarter of the way further north each.
        Assert.Equal((ObliqueProjection.Face.Top, 0, 0.125f), cells[0]);
        Assert.Equal((ObliqueProjection.Face.Top, 0, 0.875f), cells[3]);
        Assert.Equal((ObliqueProjection.Face.Top, 3, 0.375f), cells[13]);

        // The step's south face, from z = 4 up to its top 3 blocks higher, then its top.
        var topLower = 4 + (ObliqueProjection.Slope * 3);
        for (var index = 16; index < cells.Length; index++)
        {
            var centre = (index + 0.5) * 0.25;
            if (centre < topLower)
            {
                Assert.Equal(ObliqueProjection.Face.Side, cells[index].Face);
                Assert.Equal(4, cells[index].Z);
                Assert.Equal(centre - topLower, cells[index].Offset, 4);
            }
            else
            {
                Assert.Equal(ObliqueProjection.Face.Top, cells[index].Face);
                var z = (int)Math.Floor(centre - (ObliqueProjection.Slope * 3));
                Assert.Equal(z, cells[index].Z);
                Assert.Equal(centre - (ObliqueProjection.Slope * 3) - z, cells[index].Offset, 4);
            }
        }
    }

    [Fact]
    public void Flat_ground_at_the_reference_height_stays_where_the_flat_map_draws_it()
    {
        var cells = Sweep(_ => Column(ObliqueProjection.ReferenceHeight - 1), 100, 10);

        Assert.All(cells, cell => Assert.Equal(ObliqueProjection.Face.Top, cell.Face));
        Assert.Equal(Enumerable.Range(100, 10), cells.Select(cell => cell.Z));
    }

    [Fact]
    public void A_tower_shows_its_south_face_below_its_top_and_hides_what_stands_behind_it()
    {
        // A 10-block-high column at z = 105 on flat ground at the reference height.
        const int towerZ = 105;
        var cells = Sweep(z => Column(z == towerZ ? ObliqueProjection.ReferenceHeight + 9 : ObliqueProjection.ReferenceHeight - 1), 100, 20);

        var topLower = towerZ + (ObliqueProjection.Slope * 10);
        foreach (var (index, cell) in cells.Select((cell, index) => (index, cell)))
        {
            var centre = 100 + index + 0.5;
            if (centre < towerZ)
            {
                Assert.Equal((ObliqueProjection.Face.Top, (int)Math.Floor(centre)), cell);
            }
            else if (centre < topLower)
            {
                Assert.Equal((ObliqueProjection.Face.Side, towerZ), cell);
            }
            else if (centre < topLower + 1)
            {
                Assert.Equal((ObliqueProjection.Face.Top, towerZ), cell);
            }
            else
            {
                // Ground behind the tower that its top hides is skipped; what shows next is ground
                // further north, past the hidden strip.
                Assert.Equal(ObliqueProjection.Face.Top, cell.Face);
                Assert.True(cell.Z > towerZ);
            }
        }
    }

    [Fact]
    public void Unexplored_ground_is_left_transparent_and_hangs_no_face_over_the_gap()
    {
        // Explored only from z = 110 on, as a 6-block-high plateau.
        var cells = Sweep(z => z >= 110 ? Column(ObliqueProjection.ReferenceHeight + 5) : null, 100, 20);

        for (var index = 0; index < 10; index++)
        {
            Assert.Equal(ObliqueProjection.Face.None, cells[index].Face);
        }

        Assert.Contains(cells, cell => cell.Face == ObliqueProjection.Face.Side && cell.Z == 110);
    }

    [Fact]
    public void A_tree_crown_floats_over_the_ground_and_the_land_behind_shows_under_it()
    {
        // A crown topping out 9 blocks up at z = 105 over open ground at the reference height; flat
        // ground everywhere else.
        const int treeZ = 105;
        var cells = Sweep(
            z => z == treeZ
                ? Column(ObliqueProjection.ReferenceHeight + 8) with
                {
                    Relief = new MapRelief(MapRelief.EncodeHeight(ObliqueProjection.ReferenceHeight + 8), 255, 255, 0, 0, 12, MapRelief.EncodeHeight(ObliqueProjection.ReferenceHeight - 1)),
                }
                : Column(ObliqueProjection.ReferenceHeight - 1),
            100,
            20);

        Assert.Contains(cells, cell => cell.Face == ObliqueProjection.Face.Floor && cell.Z == treeZ);
        Assert.Contains(cells, cell => cell.Face == ObliqueProjection.Face.Side && cell.Z == treeZ);
        Assert.Contains(cells, cell => cell.Face == ObliqueProjection.Face.Top && cell.Z == treeZ);

        // Under the crown, in the picture, ground north of the tree shows through the open space.
        var crownSideStart = treeZ + (ObliqueProjection.Slope * (8 - ObliqueProjection.CrownThickness + 1));
        var under = cells.Where((cell, index) => 100 + index + 0.5 > treeZ + 1 && 100 + index + 0.5 < crownSideStart).ToArray();
        Assert.NotEmpty(under);
        Assert.All(under, cell => Assert.True(cell.Z > treeZ, $"ground behind the trunk, got {cell}"));
    }

    [Fact]
    public void Picking_finds_the_column_drawn_at_a_point()
    {
        const int towerZ = 205;
        ObliqueProjection.ColumnReader read = (int _, int z, out MapTerrainPixel pixel) =>
        {
            pixel = Column(z == towerZ ? 90 : ObliqueProjection.ReferenceHeight - 1);
            return true;
        };

        // The tower's top is drawn ~22 blocks north of its foot.
        var top = ObliqueProjection.PlaneZ(towerZ + 0.5f, 91);
        Assert.True(ObliqueProjection.TryPick(0, top, read, out var z, out var height));
        Assert.Equal((towerZ, 90), (z, height));

        Assert.True(ObliqueProjection.TryPick(0, 190.5f, read, out z, out _));
        Assert.Equal(190, z);
    }
}

public sealed class ObliqueTransformTests
{
    [Fact]
    public void Flat_transform_ignores_height_and_oblique_moves_high_points_up_the_screen()
    {
        var flat = new SurvivalcraftTravelMap.Map.MapTransform(new System.Numerics.Vector2(10, 20), 1f, new System.Numerics.Vector2(100, 100));
        var oblique = flat with { ObliqueSlope = ObliqueProjection.Slope };
        var low = new System.Numerics.Vector3(10, 64, 20);
        var high = new System.Numerics.Vector3(10, 84, 20);

        Assert.Equal(flat.WorldToScreen(new System.Numerics.Vector2(10, 20)), flat.WorldToScreen(high));
        Assert.Equal(flat.WorldToScreen(low), oblique.WorldToScreen(low));
        Assert.True(oblique.WorldToScreen(high).Y < oblique.WorldToScreen(low).Y - 15f);
        Assert.Equal(ObliqueProjection.Slope, oblique.ZoomAt(new System.Numerics.Vector2(5, 5), 2f).ObliqueSlope);
    }
}

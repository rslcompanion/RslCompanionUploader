using System.Text.Json;
using System.Text.Json.Nodes;
using NewParserOpus.Extractors;
using NewParserOpus.Models;
using Xunit;

namespace RslCompanionUploader.Tests;

/// <summary>
/// <c>prize.relics</c> and <c>prize.backgroundIds</c> (schema 52): the game's <c>RelicPrize</c> list folded into
/// counted entries, and the names both go on the wire under (RaidTools binds them as they are). The numbers are
/// the live Winter Titan Event (<c>soloTypeId</c> 4, 11.95.0, 2026-12-04): rewards 20 / 40 / 60 pay relic types
/// 84 / 85 / 87 at rank 2 / 3 / 4, reward 51 background 5.
/// </summary>
public sealed class PrizeRelicsTests
{
    [Fact]
    public void A_single_relic_prize_is_one_entry_with_its_type_rank_and_a_count_of_one()
    {
        var relic = Assert.Single(PrizeRelics.Build([new(87, 4, null)])!);

        Assert.Equal((87, 1, (int?)4, (int?)null), (relic.TypeId, relic.Count, relic.Rank, relic.Level));
    }

    [Fact]
    public void Identical_relics_are_counted_and_different_ranks_stay_apart_ordered_by_type()
    {
        var relics = PrizeRelics.Build([new(85, 3, null), new(84, 2, null), new(85, 3, null), new(85, 1, null)])!;

        Assert.Equal([(84, 2, 1), (85, 1, 1), (85, 3, 2)], relics.Select(r => (r.TypeId, r.Rank ?? 0, r.Count)));
    }

    [Fact]
    public void An_empty_or_unread_list_or_any_implausible_element_decodes_nothing()
    {
        // Null keeps "Relics" in otherKinds: one bad element means the layout is wrong, so no relic is invented.
        Assert.Null(PrizeRelics.Build(null));
        Assert.Null(PrizeRelics.Build([]));
        Assert.Null(PrizeRelics.Build([new(84, 2, null), new(0, null, null)]));
        Assert.Null(PrizeRelics.Build([new(84, 7, null)]));
        Assert.Null(PrizeRelics.Build([new(84, 2, -1)]));
    }

    [Fact]
    public void The_wire_names_are_relics_typeId_count_rank_and_backgroundIds_and_unset_parts_are_omitted()
    {
        var prize = new EventPrize { Relics = PrizeRelics.Build([new(84, 2, null)]), BackgroundIds = [5] };

        var json = JsonNode.Parse(JsonSerializer.Serialize(prize))!.AsObject();
        Assert.Equal(["relics", "backgroundIds"], json.Select(p => p.Key));
        Assert.Equal(["typeId", "count", "rank"], json["relics"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(5, json["backgroundIds"]![0]!.GetValue<int>());

        var empty = JsonNode.Parse(JsonSerializer.Serialize(new EventPrize()))!.AsObject();
        Assert.Empty(empty);
    }

    [Fact]
    public void A_level_set_to_zero_is_written_not_omitted()
    {
        var prize = new EventPrize { Relics = PrizeRelics.Build([new(87, 4, 0)]) };

        var relic = JsonNode.Parse(JsonSerializer.Serialize(prize))!["relics"]![0]!.AsObject();
        Assert.Equal(["typeId", "count", "rank", "level"], relic.Select(p => p.Key));
        Assert.Equal(0, relic["level"]!.GetValue<int>());
    }
}

using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Headless;

/// <summary>Commands that set up a specific situation for tests and debugging.</summary>
public partial class RunSimulator
{
    public Dictionary<string, object?> SetPlayer(System.Text.Json.JsonElement args)
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            var player = _runState.Players[0];

            if (args.TryGetProperty("max_hp", out var maxHp)) player.Creature.SetMaxHpInternal(maxHp.GetInt32());
            if (args.TryGetProperty("hp", out var hp)) player.Creature.SetCurrentHpInternal(hp.GetInt32());
            if (args.TryGetProperty("gold", out var gold)) player.Gold = gold.GetInt32();

            // Look everything up first, so that an unknown ID changes nothing.
            var relics = Models<RelicModel>(args, "relics", "RELIC");
            var deck = Models<CardModel>(args, "deck", "CARD");
            var potions = Models<PotionModel>(args, "potions", "POTION");
            if (relics != null)
            {
                foreach (var relic in player.Relics.ToList()) player.RemoveRelicInternal(relic, silent: true);
                // Sets the owner but skips pickup effects.
                foreach (var relic in relics) player.AddRelicInternal(relic.ToMutable(), silent: true);
            }
            if (deck != null)
            {
                foreach (var card in player.Deck.Cards.ToList()) _runState.RemoveCard(card);
                player.Deck.Clear(silent: true);
                foreach (var card in deck) player.Deck.AddInternal(_runState.CreateCard(card, player), silent: true);
            }
            if (potions != null)
            {
                foreach (var potion in player.Potions.ToList()) player.DiscardPotionInternal(potion, silent: true);
                foreach (var potion in potions) player.AddPotionInternal(potion.ToMutable(), silent: true);
            }

            return new Dictionary<string, object?>
            {
                ["type"] = "ok",
                ["player"] = PlayerSummary(player),
            };
        }
        catch (Exception ex) { return ErrorWithTrace("SetPlayer failed", ex); }
    }

    private static List<T>? Models<T>(System.Text.Json.JsonElement args, string key, string category)
        where T : AbstractModel =>
        args.TryGetProperty(key, out var ids)
            ? ids.EnumerateArray().Select(id => ModelDb.GetById<T>(new ModelId(category, id.GetString()!))).ToList()
            : null;

    public Dictionary<string, object?> EnterRoom(string roomType, string? encounter, string? eventId)
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            _rewardsProcessed = false;

            AbstractRoom room;
            switch (roomType)
            {
                case "combat":
                    var fight = ModelDb.GetById<EncounterModel>(new ModelId("ENCOUNTER", encounter ?? "SHRINKER_BEETLE_WEAK"));
                    room = new CombatRoom(fight.ToMutable(), _runState);
                    break;
                case "event" when eventId != null:
                    room = new EventRoom(ModelDb.GetById<EventModel>(new ModelId("EVENT", eventId)));
                    break;
                case "shop": room = new MerchantRoom(); break;
                case "rest_site": room = new RestSiteRoom(); break;
                case "treasure": room = new TreasureRoom(_runState.CurrentActIndex); break;
                default: return Error($"Unknown room type: {roomType}");
            }

            RunManager.Instance.EnterRoom(room).GetAwaiter().GetResult();
            WaitForActionExecutor();
            return DetectDecisionPoint();
        }
        catch (Exception ex) { return ErrorWithTrace("EnterRoom failed", ex); }
    }
}

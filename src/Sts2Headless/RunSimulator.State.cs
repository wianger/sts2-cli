using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Headless;

/// <summary>Decision point detection and its JSON representation.</summary>
public partial class RunSimulator
{
    private Dictionary<string, object?> DetectDecisionPoint()
    {
        if (_runState == null)
            return Error("No run in progress");

        WaitForRoomTask();

        var player = _runState.Players[0];
        if (player.Creature.IsDead)
            return GameOverState(false);
        if (HasPendingSelection)
            return PromptState();

        switch (_runState.CurrentRoom)
        {
            case null or MapRoom:
                return MapSelectState();
            case CombatRoom combatRoom:
                WaitForActionExecutor();
                // Start-of-turn effects (Tools of the Trade) open their selection while waiting.
                if (!WaitForTurn(IsPlayPhase))
                    return CombatTurnTimeoutState(player);
                if (player.Creature.IsDead)
                    return GameOverState(false);
                if (HasPendingSelection)
                    return PromptState();
                return CombatManager.Instance.IsInProgress ? CombatPlayState(player) : DetectPostCombatState(player, combatRoom);
            case EventRoom:
                return EventChoiceState();
            case RestSiteRoom restRoom:
                return RestSiteState(restRoom);
            case MerchantRoom:
                return ShopState();
            case TreasureRoom treasureRoom:
                return TreasureState(treasureRoom);
            case var room:
                return Error($"Unsupported room: {room.GetType().Name}");
        }
    }

    /// <summary>A decision response: the common fields plus the ones of this decision.</summary>
    private Dictionary<string, object?> Decision(string name, Dictionary<string, object?> fields)
    {
        fields["type"] = "decision";
        fields["decision"] = name;
        fields["context"] = RunContext();
        fields.TryAdd("player", PlayerSummary(_runState!.Players[0]));
        return fields;
    }

    /// <summary>The open prompt of an effect that waits for the player.</summary>
    private Dictionary<string, object?> PromptState()
    {
        if (_pendingBundles != null)
            return Decision("bundle_select", new()
            {
                ["bundles"] = _pendingBundles.Select((bundle, i) => new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["cards"] = bundle.Select(CardInfo).ToList(),
                }).ToList(),
            });
        if (_cardSelector.HasPendingReward)
            return CardRewardState();
        if (_pendingPotion != null)
            return Decision("potion_reward", new() { ["potion"] = PotionInfo(_pendingPotion) });
        if (_pendingRelic != null)
            return Decision("relic_reward", new() { ["relic"] = RelicInfo(_pendingRelic) });
        if (_pendingMinigame != null)
            return CrystalSphereState(_pendingMinigame);
        return Decision("card_select", new()
        {
            ["cards"] = _cardSelector.PendingOptions!.Select(IndexedCardInfo).ToList(),
            ["min_select"] = _cardSelector.PendingMinSelect,
            ["max_select"] = _cardSelector.PendingMaxSelect,
            ["can_skip"] = _cardSelector.PendingCanSkip,
            ["prompt"] = _cardSelector.PendingPrompt,
        });
    }

    /// <summary>The fields every exported card has, whatever screen it is on.</summary>
    private static Dictionary<string, object?> CardInfo(CardModel card) => CardInfo(card, PileType.None);

    private static Dictionary<string, object?> CardInfo(CardModel card, PileType pile)
    {
        var info = new Dictionary<string, object?>
        {
            ["id"] = card.Id.ToString(),
            ["name"] = card.Title,
            ["cost"] = card.EnergyCost.GetResolved(),
            ["type"] = card.Type.ToString(),
            ["rarity"] = card.Rarity.ToString(),
            ["upgraded"] = card.IsUpgraded,
            ["description"] = Description(card, pile),
            ["stats"] = BaseStats(card),
            ["keywords"] = Keywords(card) is { Count: > 0 } keywords ? keywords : null,
            ["tips"] = Tips(() => card.HoverTips),
        };
        if (card.Enchantment is { } enchantment)
        {
            info["enchantment"] = Text(enchantment.Title);
            if (enchantment.Amount != 0) info["enchantment_amount"] = enchantment.Amount;
        }
        if (card.Affliction is { } affliction)
        {
            info["affliction"] = Text(affliction.Title);
            if (affliction.Amount != 0) info["affliction_amount"] = affliction.Amount;
        }
        return info;
    }

    private static string Description(CardModel card, PileType pile = PileType.None)
    {
        try { return Plain(card.GetDescriptionForPile(pile)); }
        catch (Exception ex)
        {
            Log($"Cannot describe {card.Id}: {ex.Message}");
            return Plain(card.Description.GetRawText());
        }
    }

    private static Dictionary<string, object?> PotionInfo(PotionModel potion) => new()
    {
        ["id"] = potion.Id.Entry,
        ["name"] = Text(potion.Title),
        ["description"] = Text(potion.DynamicDescription),
        ["target_type"] = potion.TargetType.ToString(),
        ["tips"] = Tips(() => potion.ExtraHoverTips),
    };

    /// <summary>What the game explains when the mouse is over an item: keywords, powers, and the cards or potions it gives.</summary>
    private static List<Dictionary<string, object?>>? Tips(Func<IEnumerable<IHoverTip>> read)
    {
        try
        {
            var tips = IHoverTip.RemoveDupes(read()).Select(tip => tip switch
            {
                CardHoverTip { Card: var card } => new Dictionary<string, object?>
                {
                    ["title"] = card.Title,
                    ["description"] = Description(card),
                    ["cost"] = card.EnergyCost.GetResolved(),
                    ["type"] = card.Type.ToString(),
                },
                HoverTip text => new() { ["title"] = Plain(text.Title ?? ""), ["description"] = Plain(text.Description) },
                _ => throw new NotSupportedException(tip.GetType().Name),
            }).ToList();
            return tips.Count > 0 ? tips : null;
        }
        catch (Exception ex)
        {
            Log($"Cannot read hover tips: {ex.Message}");
            return null;
        }
    }

    private static Dictionary<string, object?> IndexedCardInfo(CardModel card, int index)
    {
        var info = CardInfo(card);
        info["index"] = index;
        info["after_upgrade"] = GetUpgradedInfo(card);
        return info;
    }

    private static List<string> Keywords(CardModel card) =>
        card.Keywords.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();

    private static Dictionary<string, object?>? BaseStats(CardModel card)
    {
        var stats = card.DynamicVars.Values.ToDictionary(v => v.Name.ToLowerInvariant(), v => (object?)(int)v.BaseValue);
        return stats.Count > 0 ? stats : null;
    }

    private static List<Dictionary<string, object?>>? Powers(Creature? creature)
    {
        var powers = creature?.Powers.Select(p => new Dictionary<string, object?>
        {
            ["id"] = p.Id.Entry,
            ["name"] = Text(p.Title),
            ["description"] = PowerDescription(p),
            ["amount"] = p.DisplayAmount,
            ["debuff"] = p.TypeForCurrentAmount == PowerType.Debuff,
        }).ToList();
        return powers?.Count > 0 ? powers : null;
    }

    private static string PowerDescription(PowerModel power)
    {
        // The first tooltip is the power's own text with every number filled in. Hidden powers have none.
        try { return power.HoverTips.OfType<HoverTip>().Select(tip => Plain(tip.Description)).FirstOrDefault() ?? ""; }
        catch (Exception ex)
        {
            Log($"Cannot describe {power.Id}: {ex.Message}");
            return Plain(power.Description.GetRawText());
        }
    }

    /// <summary>
    /// Map points the player may enter next, using the engine's own travel rule (which also covers
    /// free travel, e.g. Winged Boots). A new act begins at its starting point, the Ancient.
    /// </summary>
    private IEnumerable<MapPoint> TravelablePoints()
    {
        var current = _runState!.CurrentMapPoint;
        if (current == null) return [_runState.Map.StartingMapPoint];
        // The free-travel rule looks at grid rows only, so boss nodes always come from the edges.
        return MapTravel.GetTravelablePointsFrom(_runState, current).Union(
            current.Children.Where(c => c.PointType == MapPointType.Boss));
    }

    private Dictionary<string, object?> MapSelectState() => Decision("map_select", new()
    {
        ["choices"] = TravelablePoints().Select(MapNode).ToList(),
    });

    private static Dictionary<string, object?> MapNode(MapPoint point) => new()
    {
        ["col"] = point.coord.col,
        ["row"] = point.coord.row,
        ["type"] = point.PointType.ToString(),
        // Marked by a relic or card (Fur Coat, Spoils Map).
        ["marks"] = point.Quests.Select(quest => new Dictionary<string, object?>
        {
            ["id"] = quest.Id.Entry,
            ["name"] = quest switch { RelicModel relic => Text(relic.Title), CardModel card => card.Title, _ => null },
        }).ToList() is { Count: > 0 } marks ? marks : null,
    };

    private Dictionary<string, object?> CombatPlayState(Player player)
    {
        var pcs = player.PlayerCombatState!;
        var combat = CombatManager.Instance.DebugOnlyGetState()!;
        // The same order as TryPickEnemy uses, so an index means the same enemy everywhere.
        var enemies = combat.Enemies.Where(e => e.IsAlive).ToList();

        var fields = new Dictionary<string, object?>
        {
            ["round"] = combat.RoundNumber,
            ["last_turn"] = pcs.TurnNumber > 1 ? DamageAfterLastTurn(player) : null,
            ["energy"] = pcs.Energy,
            ["max_energy"] = pcs.MaxEnergy,
            ["hand"] = pcs.Hand.Cards.Select((card, i) => HandCardInfo(card, i, enemies)).ToList(),
            ["enemies"] = enemies.Select((e, i) =>
            {
                var info = EnemyInfo(e, combat.PlayerCreatures);
                info["index"] = i;
                return info;
            }).ToList(),
            // Defeated enemies that stay in the fight, because they come back (Decimillipede). They cannot be targeted.
            ["reviving"] = combat.Enemies.Where(e => e.IsDead).Select(e => EnemyInfo(e, combat.PlayerCreatures)).ToList()
                is { Count: > 0 } reviving ? reviving : null,
            ["player_powers"] = Powers(player.Creature),
            ["draw_pile_count"] = pcs.DrawPile.Cards.Count,
            ["discard_pile_count"] = pcs.DiscardPile.Cards.Count,
            ["exhaust_pile_count"] = pcs.ExhaustPile.Cards.Count,
        };

        if (pcs.OrbQueue.Orbs.Count > 0)
        {
            fields["orbs"] = pcs.OrbQueue.Orbs.Select((orb, i) => new Dictionary<string, object?>
            {
                ["index"] = i,
                ["name"] = Text(orb.Title),
                ["type"] = orb.GetType().Name.Replace("Orb", ""),
                ["passive"] = (int)orb.PassiveVal,
                ["evoke"] = (int)orb.EvokeVal,
                ["tips"] = Tips(() => orb.HoverTips),
            }).ToList();
            fields["orb_slots"] = pcs.OrbQueue.Capacity;
        }
        if (pcs.Stars > 0 || player.Character is Regent)
            fields["stars"] = pcs.Stars;
        if (pcs.Arrows.Count > 0)
            fields["arrows"] = new Dictionary<string, object?> { ["available"] = pcs.AvailableArrowCount, ["total"] = pcs.Arrows.Count };
        // The melodies played this turn (Fool).
        var melodies = new[] { CardTag.Wah, CardTag.Cho, CardTag.Ki }.Where(tag => MelodyCmd.HasMelody(player, tag)).ToList();
        if (melodies.Count > 0)
            fields["melodies"] = melodies.Select(tag => tag.ToString()).ToList();
        if (player.Osty is { } osty)
            fields["osty"] = new Dictionary<string, object?>
            {
                ["name"] = osty.Name,
                ["hp"] = osty.CurrentHp,
                ["max_hp"] = osty.MaxHp,
                ["block"] = osty.Block,
                ["alive"] = osty.IsAlive,
            };
        return Decision("combat_play", fields);
    }

    /// <summary>What hit the player between their last action of the previous turn and the start of this one.</summary>
    private static Dictionary<string, object?> DamageAfterLastTurn(Player player)
    {
        var hits = CombatManager.Instance.History.Entries.Where(entry => entry.HappenedLastPlayerTurn(player)).Reverse()
            .TakeWhile(entry => entry is not (CardPlayFinishedEntry or PotionUsedEntry))
            .OfType<DamageReceivedEntry>().Where(entry => entry.Receiver == player.Creature).ToList();
        return new()
        {
            ["damage_taken"] = hits.Sum(hit => hit.Result.UnblockedDamage),
            ["damage_blocked"] = hits.Sum(hit => hit.Result.BlockedDamage),
        };
    }

    private static Dictionary<string, object?> EnemyInfo(Creature enemy, IReadOnlyList<Creature> players) => new()
    {
        ["id"] = enemy.Monster?.Id.Entry,
        ["name"] = enemy.Name,
        ["hp"] = enemy.CurrentHp,
        ["max_hp"] = enemy.MaxHp,
        ["block"] = enemy.Block,
        ["intents"] = enemy.Monster?.NextMove?.Intents.Select(intent => IntentInfo(intent, enemy, players)).ToList()
            is { Count: > 0 } intents ? intents : null,
        ["powers"] = Powers(enemy),
    };

    private static Dictionary<string, object?> IntentInfo(AbstractIntent intent, Creature enemy, IReadOnlyList<Creature> players)
    {
        var info = new Dictionary<string, object?> { ["type"] = intent.IntentType.ToString() };
        if (intent is AttackIntent attack)
        {
            // "damage" is per hit, like in the game's intent description (#67).
            info["damage"] = attack.GetSingleDamage(players, enemy);
            if (attack.Repeats > 1)
            {
                info["hits"] = attack.Repeats;
                info["total_damage"] = attack.GetTotalDamage(players, enemy);
            }
        }
        if (intent.HasIntentTip)
            info["description"] = Plain(intent.GetHoverTip(players, enemy).Description);
        return info;
    }

    /// <summary>A card in hand, with the values it would have if it were played now.</summary>
    private static Dictionary<string, object?> HandCardInfo(CardModel card, int index, List<Creature> enemies)
    {
        // The preview fills in Strength, Weak, Frail, the current Block and so on (#65 #69 #70 #71 #74 #75).
        var info = WithPreview(card, CardPreviewMode.Normal, card.CurrentTarget, stats =>
        {
            var shown = CardInfo(card, PileType.Hand);
            shown["stats"] = stats.Count > 0 ? stats : null;
            return shown;
        });
        info["index"] = index;
        info["can_play"] = card.CanPlay(out _, out _) && HasTarget(card.TargetType);
        info["target_type"] = card.TargetType.ToString();
        if (card.CurrentStarCost > 0) info["star_cost"] = card.CurrentStarCost;

        // One value cannot capture target-specific modifiers (Vulnerable #60, Slow #77), so repeat
        // the preview for each enemy, as the game does for cards with several targets.
        if (card.Type == CardType.Attack && card.TargetType is TargetType.AnyEnemy or TargetType.AllEnemies)
            info["damage_by_target"] = enemies.Select((enemy, i) =>
                WithPreview(card, CardPreviewMode.MultiCreatureTargeting, enemy, stats => DamageRow(card, stats, enemy, i))).ToList();
        return info;
    }

    /// <summary>
    /// Read a card while its preview values are set. The preview lives on the card itself and has to be
    /// cleared again, or playing the card fails (Momentum Strike).
    /// </summary>
    private static T WithPreview<T>(CardModel card, CardPreviewMode mode, Creature? target, Func<Dictionary<string, object?>, T> read)
    {
        card.DynamicVars.ClearPreview();
        try
        {
            card.UpdateDynamicVarPreview(mode, target, card.DynamicVars);
            return read(card.DynamicVars.Values.ToDictionary(v => v.Name.ToLowerInvariant(), v => (object?)(int)v.PreviewValue));
        }
        finally { card.DynamicVars.ClearPreview(); }
    }

    private static Dictionary<string, object?> DamageRow(CardModel card, Dictionary<string, object?> stats, Creature target, int index)
    {
        var row = new Dictionary<string, object?> { ["target_index"] = index, ["name"] = target.Name };
        var damage = stats.GetValueOrDefault("calculateddamage") is int and > 0 ? stats["calculateddamage"] : stats.GetValueOrDefault("damage");
        // The number of hits is a variable of the card, the energy for X-cost attacks (Whirlwind #82),
        // or, for Dismantle (#78), only known to the code that plays it.
        var hits = stats.GetValueOrDefault("repeat") is int and > 1 and var repeat ? repeat
            : card.EnergyCost.CostsX ? card.Owner.PlayerCombatState!.Energy
            : card is Dismantle && target.HasPower<VulnerablePower>() ? 2 : 1;
        if (damage is int perHit)
        {
            row["damage"] = perHit;
            if (hits > 1) row["total_damage"] = perHit * hits;
        }
        if (hits > 1) row["repeat"] = hits;
        return row;
    }

    private Dictionary<string, object?> DetectPostCombatState(Player player, CombatRoom combatRoom)
    {
        // Offer the rewards once, through the engine's own reward flow. It pauses at every prompt
        // (card rewards, card removal), so it runs as a room task like event options do.
        if (!_rewardsProcessed)
        {
            _rewardsProcessed = true;
            _goldBeforeCombat = player.Gold;
            _pendingRoomTask = Task.Run(() => CollectCombatRewards(player, combatRoom));
            return DetectDecisionPoint();
        }

        // Boss → second boss (Ascension 10, final act), next act, or victory. The engine rules:
        // the first boss of a double-boss act leads back to the map, and the last act has no next.
        var map = _runState!.Map;
        var secondBossAhead = map.SecondBossMapPoint != null && _runState.CurrentMapPoint == map.BossMapPoint;
        if (combatRoom.RoomType == RoomType.Boss && !secondBossAhead)
        {
            if (_runState.CurrentActIndex >= _runState.Acts.Count - 1)
                return GameOverState(true);
            Log("Boss defeated, entering next act");
            RunManager.Instance.EnterNextAct().GetAwaiter().GetResult();
            WaitForActionExecutor();
            return DetectDecisionPoint();
        }

        return LeaveRoom();
    }

    private async Task CollectCombatRewards(Player player, CombatRoom combatRoom)
    {
        var set = new RewardsSet(player).WithRewardsFromRoom(combatRoom);
        await set.GenerateWithoutOffering();
        // Gold and potions that fit are taken automatically; the card choices come last.
        foreach (var reward in set.Rewards.OrderBy(r => r is CardReward).ToList())
        {
            if (!await WantsReward(reward) || !await reward.SelectUnsynchronized())
                reward.OnSkipped();
        }
    }

    private Dictionary<string, object?> CardRewardState() => Decision("card_reward", new()
    {
        ["cards"] = _cardSelector.RewardCards.Select(r => r.Card).Select(IndexedCardInfo).ToList(),
        ["can_skip"] = _cardSelector.RewardAlternatives.Any(a => a.OptionId == "Skip"),
        ["alternatives"] = _cardSelector.RewardAlternatives.Where(a => a.OptionId != "Skip").Select(a => new Dictionary<string, object?>
        {
            ["id"] = a.OptionId,
            ["name"] = Text(a.Title),
        }).ToList(),
        ["gold_earned"] = _runState!.CurrentRoom is CombatRoom ? _runState.Players[0].Gold - _goldBeforeCombat : 0,
    });

    /// <summary>Finish the current room. A fight inside an event returns to the event, everything else to the map.</summary>
    private Dictionary<string, object?> LeaveRoom()
    {
        var room = _runState!.CurrentRoom;
        RunManager.Instance.ProceedFromTerminalRewardsScreenAsync().GetAwaiter().GetResult();
        _syncCtx.Pump();
        if (_runState.CurrentRoom == room)
            RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult();
        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> EventChoiceState()
    {
        var localEvent = RunManager.Instance.EventSynchronizer.GetLocalEvent();
        if (localEvent.IsFinished)
            return LeaveRoom();
        if (localEvent.CurrentOptions.Count == 0)
            return Error($"Event {localEvent.Id.Entry} offers no options");

        string EventText(LocString text)
        {
            localEvent.DynamicVars.AddTo(text);
            return Text(text);
        }

        return Decision("event_choice", new()
        {
            ["event_name"] = Text(localEvent.Title),
            ["description"] = localEvent.Description == null ? null : EventText(localEvent.Description),
            ["options"] = localEvent.CurrentOptions.Select((option, i) => new Dictionary<string, object?>
            {
                ["index"] = i,
                ["title"] = EventText(option.Title),
                ["description"] = EventText(option.Description),
                ["text_key"] = option.TextKey,
                ["is_locked"] = option.IsLocked,
                ["will_kill"] = option.WillKillPlayer?.Invoke(_runState!.Players[0]) ?? false,
                ["tips"] = Tips(() => option.HoverTips),
            }).ToList(),
        });
    }

    private Dictionary<string, object?> RestSiteState(RestSiteRoom room)
    {
        // The engine clears the options once the visit is used up.
        if (room.Options.Count == 0)
            return LeaveRoom();
        return Decision("rest_site", new()
        {
            ["options"] = room.Options.Select((option, i) => new Dictionary<string, object?>
            {
                ["index"] = i,
                ["option_id"] = option.OptionId,
                ["name"] = Text(option.Title),
                ["description"] = Text(option.Description),
                ["is_enabled"] = option.IsEnabled,
            }).ToList(),
            ["can_leave"] = CanLeave(room),
        });
    }

    private Dictionary<string, object?> ShopState()
    {
        var inventory = RunManager.Instance.MerchantSynchronizer.GetLocalInventory();
        return Decision("shop", new()
        {
            ["cards"] = inventory.CharacterCardEntries.Concat(inventory.ColorlessCardEntries).Select((entry, i) =>
            {
                var card = entry.CreationResult?.Card; // gone once it is sold
                var info = card == null ? new() : IndexedCardInfo(card, i);
                if (card != null)
                {
                    info["card_cost"] = info["cost"];
                    // The card for sale can have uninitialized DynamicVars (#68), so read them from a clone.
                    info["stats"] = BaseStats(CloneAtLevel(card, card.CurrentUpgradeLevel));
                }
                info["on_sale"] = entry.IsOnSale;
                return Offer(info, entry, i);
            }).ToList(),
            ["relics"] = inventory.RelicEntries.Select((entry, i) =>
                Offer(entry.Model is { } relic ? RelicInfo(relic) : new(), entry, i)).ToList(),
            ["potions"] = inventory.PotionEntries.Select((entry, i) =>
                Offer(entry.Model is { } potion ? PotionInfo(potion) : new(), entry, i)).ToList(),
            ["card_removal_cost"] = inventory.CardRemovalEntry?.Cost,
        });
    }

    private static Dictionary<string, object?> Offer(Dictionary<string, object?> info, MerchantEntry entry, int index)
    {
        info["index"] = index;
        info["cost"] = entry.Cost;
        info["is_stocked"] = entry.IsStocked;
        return info;
    }

    private Dictionary<string, object?> TreasureState(TreasureRoom room)
    {
        if (_openedChest == room)
        {
            WaitForActionExecutor();
            return LeaveRoom();
        }
        _openedChest = room;
        _pendingRoomTask = Task.Run(() => OpenChest(room));
        return DetectDecisionPoint();
    }

    /// <summary>The steps of the game's NTreasureRoom: gold, extra rewards, then the relic.</summary>
    private async Task OpenChest(TreasureRoom room)
    {
        await room.DoNormalRewards();
        await room.DoExtraRewardsIfNeeded();
        var picking = RunManager.Instance.TreasureRoomRelicSynchronizer;
        if (picking.CurrentRelics?.FirstOrDefault() is not { } relic) return;

        // Picking or skipping ends the session, which has to happen before the next chest (#56).
        if (!await WantsRelic(relic))
        {
            picking.SkipRelicLocally();
            return;
        }
        var awarded = new TaskCompletionSource();
        void OnAwarded(List<RelicPickingResult> results, bool isFinished) => awarded.TrySetResult();
        picking.RelicsAwarded += OnAwarded;
        try
        {
            picking.PickRelicLocally(0);
            await awarded.Task;
        }
        finally { picking.RelicsAwarded -= OnAwarded; }
        // Handing over the relic is the job of a UI node in the game.
        await RelicCmd.Obtain(relic.ToMutable(), _runState!.Players[0]);
    }

    private Dictionary<string, object?> GameOverState(bool isVictory)
    {
        var player = PlayerSummary(_runState!.Players[0]);
        if (!isVictory) player["hp"] = 0; // the engine resets it after a defeat
        return Decision("game_over", new()
        {
            ["victory"] = isVictory,
            ["score"] = ScoreUtility.CalculateScore(_runState, isVictory),
            ["ascension"] = _runState.AscensionLevel,
            ["seed"] = _runState.Rng.StringSeed,
            ["player"] = player,
        });
    }

    /// <summary>Compute what a card would look like after upgrading (stats + cost + description).</summary>
    private static Dictionary<string, object?>? GetUpgradedInfo(CardModel card)
    {
        if (!card.IsUpgradable) return null;
        var clone = CloneAtLevel(card, card.CurrentUpgradeLevel + 1);
        var added = Keywords(clone).Except(Keywords(card)).ToList();
        var removed = Keywords(card).Except(Keywords(clone)).ToList();
        return new Dictionary<string, object?>
        {
            ["cost"] = clone.EnergyCost.GetResolved(),
            ["stats"] = BaseStats(clone),
            ["description"] = Description(clone),
            ["added_keywords"] = added.Count > 0 ? added : null,
            ["removed_keywords"] = removed.Count > 0 ? removed : null,
        };
    }

    private static CardModel CloneAtLevel(CardModel card, int level)
    {
        var clone = ModelDb.GetById<CardModel>(card.Id).ToMutable();
        for (var i = 0; i < level; i++)
        {
            clone.UpgradeInternal();
            clone.FinalizeUpgradeInternal();
        }
        return clone;
    }

    private static Dictionary<string, object?> PlayerSummary(Player player)
    {
        return new Dictionary<string, object?>
        {
            ["name"] = Text(player.Character.Title),
            ["hp"] = player.Creature.CurrentHp,
            ["max_hp"] = player.Creature.MaxHp,
            ["block"] = player.Creature.Block,
            ["gold"] = player.Gold,
            ["relics"] = player.Relics.Select(RelicInfo).ToList(),
            ["potions"] = player.Potions.Select((p, i) =>
            {
                var info = PotionInfo(p);
                info["index"] = i;
                info["can_use"] = CanUse(p);
                return info;
            }).ToList(),
            ["potion_slots"] = player.MaxPotionCount,
            ["deck_size"] = player.Deck.Cards.Count,
        };
    }

    private static Dictionary<string, object?> RelicInfo(RelicModel relic) => new()
    {
        ["id"] = relic.Id.Entry,
        ["name"] = Text(relic.Title),
        ["description"] = Text(relic.DynamicDescription),
        ["counter"] = relic.ShowCounter ? relic.DisplayAmount : null,
        ["status"] = relic.IsMelted ? "Melted" : relic.IsUsedUp ? "UsedUp" : relic.Status.ToString(),
        ["tips"] = Tips(() => relic.HoverTipsExcludingRelic),
    };

    /// <summary>Common context added to every decision point.</summary>
    private Dictionary<string, object?> RunContext()
    {
        static Dictionary<string, object?>? Boss(EncounterModel? boss) =>
            boss == null ? null : new() { ["id"] = boss.Id.Entry, ["name"] = Text(boss.Title) };

        return new()
        {
            ["act"] = _runState!.CurrentActIndex + 1,
            ["act_name"] = Text(_runState.Act.Title),
            ["floor"] = _runState.ActFloor,
            ["room_type"] = _runState.CurrentRoom?.RoomType.ToString(),
            ["boss"] = Boss(_runState.Act.BossEncounter),
            ["second_boss"] = Boss(_runState.Act.SecondBossEncounter),
        };
    }

    /// <summary>The cards of the deck. Not part of every decision, because it is long and seldom changes.</summary>
    public Dictionary<string, object?> GetDeck() => _runState == null ? Error("No run in progress") : new()
    {
        ["type"] = "deck",
        ["cards"] = _runState.Players[0].Deck.Cards.Select(IndexedCardInfo).ToList(),
    };

    /// <summary>
    /// Contents of the combat piles. The draw pile is sorted, because the player may not know its order.
    /// </summary>
    public Dictionary<string, object?> GetPiles()
    {
        var pcs = _runState?.Players[0].PlayerCombatState;
        if (pcs == null || !CombatManager.Instance.IsInProgress)
            return Error("Not in combat");
        return new Dictionary<string, object?>
        {
            ["type"] = "piles",
            ["draw"] = pcs.DrawPile.Cards.OrderBy(c => c.Id.Entry).ThenBy(c => c.CurrentUpgradeLevel).Select(CardInfo).ToList(),
            ["discard"] = pcs.DiscardPile.Cards.Select(CardInfo).ToList(),
            ["exhaust"] = pcs.ExhaustPile.Cards.Select(CardInfo).ToList(),
        };
    }

    public Dictionary<string, object?> GetFullMap()
    {
        if (_runState == null)
            return Error("No run in progress");

        var map = _runState.Map;
        var current = _runState.CurrentMapPoint;

        // Ascension 10 puts a second boss behind the first one in the final act.
        Dictionary<string, object?>? BossNode(MapPoint? point, EncounterModel? encounter)
        {
            if (point == null || encounter == null) return null;
            var node = MapNode(point);
            node["id"] = encounter.Id.Entry;
            node["name"] = Text(encounter.Title);
            return node;
        }

        return new()
        {
            ["type"] = "map",
            ["context"] = RunContext(),
            ["rows"] = Enumerable.Range(0, map.GetRowCount()).Select(row => map.GetPointsInRow(row).Select(point =>
            {
                var node = MapNode(point);
                node["children"] = point.Children.Select(c => new { c.coord.col, c.coord.row }).ToList();
                node["visited"] = _runState.VisitedMapCoords.Contains(point.coord);
                node["current"] = point == current;
                return node;
            }).ToList()).Where(row => row.Count > 0).ToList(),
            ["boss"] = BossNode(map.BossMapPoint, _runState.Act.BossEncounter),
            ["second_boss"] = BossNode(map.SecondBossMapPoint, _runState.Act.SecondBossEncounter),
            ["current_coord"] = current == null ? null : new { current.coord.col, current.coord.row },
        };
    }
}

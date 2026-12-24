using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Entities.Creatures;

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

        // Check game over (death)
        if (player.Creature != null && player.Creature.IsDead)
        {
            return GameOverState(false);
        }

        // Check if there's a pending bundle selection (Scroll Boxes: pick 1 of N packs)
        if (_pendingBundles != null && _pendingBundleTcs != null && !_pendingBundleTcs.Task.IsCompleted)
        {
            var bundles = _pendingBundles.Select((bundle, i) => new Dictionary<string, object?>
            {
                ["index"] = i,
                ["cards"] = bundle.Select(CardInfo).ToList(),
            }).ToList();

            return new Dictionary<string, object?>
            {
                ["type"] = "decision",
                ["decision"] = "bundle_select",
                ["context"] = RunContext(),
                ["bundles"] = bundles,
                ["player"] = PlayerSummary(player),
            };
        }

        if (_cardSelector.HasPendingReward)
            return CardRewardState(player);

        if (_pendingPotion != null)
            return new Dictionary<string, object?>
            {
                ["type"] = "decision",
                ["decision"] = "potion_reward",
                ["context"] = RunContext(),
                ["potion"] = PotionInfo(_pendingPotion),
                ["player"] = PlayerSummary(player),
            };

        if (_pendingMinigame != null)
            return CrystalSphereState(_pendingMinigame, player);

        if (_cardSelector.HasPending)
            return CardSelectState(player);

        // Check if RunManager reports game over (victory)
        if (RunManager.Instance.IsGameOver)
        {
            return GameOverState(true);
        }

        var room = _runState.CurrentRoom;

        // Map room — need to select a node
        if (room is MapRoom || room == null)
        {
            return MapSelectState();
        }

        // Combat room
        if (room is CombatRoom combatRoom)
        {
            // With Task.Yield() patched, combat init should be synchronous
            _syncCtx.Pump();
            WaitForActionExecutor();

            // Start-of-turn effects (Tools of the Trade) open their selection during the pump above.
            if (_cardSelector.HasPending)
                return CardSelectState(player);

            if (CombatManager.Instance.IsInProgress && IsPlayPhase())
            {
                return CombatPlayState(player);
            }
            if (!CombatManager.Instance.IsInProgress || (player.Creature != null && player.Creature.IsDead))
            {
                return DetectPostCombatState(player, combatRoom);
            }
            // Fallback: brief wait
            for (int i = 0; i < 20; i++)
            {
                _syncCtx.Pump();
                Thread.Sleep(5);
                if (IsPlayPhase()) return CombatPlayState(player);
                if (!CombatManager.Instance.IsInProgress) return DetectPostCombatState(player, combatRoom);
            }
            return CombatPlayState(player);
        }

        // Event room
        if (room is EventRoom eventRoom)
        {
            return EventChoiceState(eventRoom);
        }

        // Rest site
        if (room is RestSiteRoom restRoom)
        {
            return RestSiteState(restRoom);
        }

        // Merchant/Shop
        if (room is MerchantRoom merchantRoom)
        {
            return ShopState(merchantRoom, player);
        }

        // Treasure room
        if (room is TreasureRoom treasureRoom)
        {
            return TreasureState(treasureRoom);
        }

        return Error($"Unsupported room: {room.GetType().Name}");
    }

    private Dictionary<string, object?> CardSelectState(Player player) => new()
    {
        ["type"] = "decision",
        ["decision"] = "card_select",
        ["context"] = RunContext(),
        ["cards"] = _cardSelector.PendingOptions!.Select(IndexedCardInfo).ToList(),
        ["min_select"] = _cardSelector.PendingMinSelect,
        ["max_select"] = _cardSelector.PendingMaxSelect,
        ["can_skip"] = _cardSelector.PendingCanSkip,
        ["prompt"] = _cardSelector.PendingPrompt,
        ["player"] = PlayerSummary(player),
    };

    /// <summary>The fields every exported card has, whatever screen it is on.</summary>
    private static Dictionary<string, object?> CardInfo(CardModel card)
    {
        var info = new Dictionary<string, object?>
        {
            ["id"] = card.Id.ToString(),
            ["name"] = card.Title,
            ["cost"] = card.EnergyCost.GetResolved(),
            ["type"] = card.Type.ToString(),
            ["rarity"] = card.Rarity.ToString(),
            ["upgraded"] = card.IsUpgraded,
            ["description"] = Description(card),
            ["stats"] = BaseStats(card),
            ["keywords"] = Keywords(card) is { Count: > 0 } keywords ? keywords : null,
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
    };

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
            ["amount"] = p.Amount,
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
        var map = _runState?.Map;
        if (map == null) return Enumerable.Empty<MapPoint>();
        var current = _runState!.CurrentMapPoint;
        if (current == null) return new[] { map.StartingMapPoint };
        // The free-travel rule looks at grid rows only, so boss nodes always come from the edges.
        return MapTravel.GetTravelablePointsFrom(_runState, current).Union(
            current.Children.Where(c => c.PointType == MapPointType.Boss));
    }

    private Dictionary<string, object?> MapSelectState()
    {
        var map = _runState?.Map;
        if (map == null)
        {
            Log("Map is null, generating...");
            try
            {
                RunManager.Instance.GenerateMap().GetAwaiter().GetResult();
                _syncCtx.Pump();
                map = _runState?.Map;
            }
            catch (Exception ex)
            {
                Log($"GenerateMap failed: {ex.Message}");
            }
            if (map == null)
                return Error("No map available");
        }
        var choices = TravelablePoints().Select(point => new Dictionary<string, object?>
        {
            ["col"] = (int)point.coord.col,
            ["row"] = (int)point.coord.row,
            ["type"] = point.PointType.ToString(),
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "map_select",
            ["context"] = RunContext(),
            ["choices"] = choices,
            ["player"] = PlayerSummary(_runState!.Players[0]),
            ["act"] = _runState.CurrentActIndex + 1,
            ["act_name"] = Text(_runState.Act.Title),
            ["floor"] = _runState.ActFloor,
        };
    }

    private Dictionary<string, object?> CombatPlayState(Player player)
    {
        var pcs = player.PlayerCombatState;
        var combatState = CombatManager.Instance.DebugOnlyGetState();

        // Track last known HP for accurate game_over reporting (BUG-005)
        if (player.Creature != null && player.Creature.CurrentHp > 0)
            _lastKnownHp = player.Creature.CurrentHp;

        // Alive enemies in the same order play_card's AnyEnemy targeting uses, so
        // damage_by_target[i].target_index aligns with the target_index clients pass.
        var aliveEnemiesForTargeting = combatState?.Enemies?
            .Where(e => e != null && e.IsAlive).ToList() ?? new();

        var hand = pcs?.Hand?.Cards?.Select((c, i) =>
        {
            // Export the *currently resolved* stat values, not the card base: refresh the
            // DynamicVar previews (mirrors NCard.UpdateVisuals) so damage reflects Strength/Weak,
            // block reflects Frail, calculateddamage reflects current Block, etc. ClearPreview
            // resets PreviewValue to BaseValue, and only damage/block/calculated vars override it,
            // so reading PreviewValue uniformly is safe. Issues #65 #69 #70 #71 #74 #75.
            var stats = new Dictionary<string, object?>();
            var description = "";
            try
            {
                c.DynamicVars.ClearPreview();
                c.UpdateDynamicVarPreview(
                    MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.Normal,
                    c.CurrentTarget, c.DynamicVars);
                foreach (var dv in c.DynamicVars.Values)
                {
                    stats[dv.Name.ToLowerInvariant()] = (int)dv.PreviewValue;
                }
                description = Description(c, PileType.Hand);
                // Restore the live card to base state. UpdateDynamicVarPreview mutates the
                // card's preview (and for self-cost cards like Momentum Strike, leaving it in
                // preview state corrupts the subsequent PlayCardAction — card stays in hand).
                c.DynamicVars.ClearPreview();
            }
            catch { }

            // Per-target resolved damage for attack cards: the scalar `stats` above use the
            // card's CurrentTarget, but a single value can't capture target-specific modifiers
            // (Vulnerable #60, Slow #77) or conditional hit counts (Dismantle #78, X-cost
            // Whirlwind #82). Re-run the preview per enemy via MultiCreatureTargeting, the same
            // path the game uses to draw multi-target previews, and read the resolved vars.
            List<Dictionary<string, object?>>? damageByTarget = null;
            if (c.Type == CardType.Attack && aliveEnemiesForTargeting.Count > 0
                && (c.TargetType == TargetType.AnyEnemy || c.TargetType == TargetType.AllEnemies))
            {
                damageByTarget = new List<Dictionary<string, object?>>();
                for (int ti = 0; ti < aliveEnemiesForTargeting.Count; ti++)
                {
                    var tgt = aliveEnemiesForTargeting[ti];
                    try
                    {
                        c.DynamicVars.ClearPreview();
                        c.UpdateDynamicVarPreview(
                            MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.MultiCreatureTargeting,
                            tgt, c.DynamicVars);
                        var tstats = new Dictionary<string, object?>();
                        foreach (var dv in c.DynamicVars.Values)
                            tstats[dv.Name.ToLowerInvariant()] = (int)dv.PreviewValue;

                        // Per-hit damage = calculateddamage (override cards) or damage.
                        int? perHit = tstats.TryGetValue("calculateddamage", out var cdv) && cdv is int cdi && cdi > 0
                            ? cdi
                            : (tstats.TryGetValue("damage", out var dv2) && dv2 is int di ? di : (int?)null);
                        // Hit count: explicit `repeat` var if present, else for X-cost attacks
                        // the hit count is the current X (= available energy), e.g. Whirlwind (#82).
                        int repeat = tstats.TryGetValue("repeat", out var rv) && rv is int ri && ri > 0 ? ri : 1;
                        if (repeat == 1 && c.EnergyCost?.CostsX == true && pcs != null)
                            repeat = pcs.Energy;
                        // Dismantle hits twice when the target is Vulnerable (#78). The doubled
                        // hit count lives in Dismantle.OnPlay, not in any DynamicVar preview or
                        // the Hook.ModifyAttackHitCount path (which needs an AttackCommand we
                        // don't have at preview time), so it's special-cased by card entry.
                        if (repeat == 1 && c.Id.Entry == "DISMANTLE" && tgt.Powers != null
                            && tgt.Powers.Any(p => p?.Id.Entry == "VULNERABLE_POWER"))
                            repeat = 2;

                        var row = new Dictionary<string, object?>
                        {
                            ["target_index"] = ti,
                            ["name"] = tgt.Name,
                        };
                        if (perHit != null) row["damage"] = perHit;
                        if (repeat > 1)
                        {
                            row["repeat"] = repeat;
                            if (perHit != null) row["total_damage"] = perHit * repeat;
                        }
                        damageByTarget.Add(row);
                    }
                    catch { }
                    finally { c.DynamicVars.ClearPreview(); }
                }
            }

            // Use CurrentStarCost (combat-modified) for UI/can_play; BaseStarCost ignores temporary reductions.
            var starCost = c.CurrentStarCost;
            var cardInfo = CardInfo(c);
            cardInfo["index"] = i;
            if (description != "") cardInfo["description"] = description;
            cardInfo["can_play"] = c.CanPlay(out _, out _);
            cardInfo["target_type"] = c.TargetType.ToString();
            cardInfo["stats"] = stats.Count > 0 ? stats : null;
            if (starCost > 0)
            {
                cardInfo["star_cost"] = starCost;
                // BUG-007: Override can_play for star-cost cards when player lacks stars
                if (pcs != null && pcs.Stars < starCost)
                    cardInfo["can_play"] = false;
            }
            if (damageByTarget != null && damageByTarget.Count > 0)
                cardInfo["damage_by_target"] = damageByTarget;
            return cardInfo;
        }).ToList() ?? new();

        var playerCreatures = combatState?.PlayerCreatures?.ToList();

        var enemies = combatState?.Enemies?
            .Where(e => e != null && e.IsAlive)
            .Select((e, i) =>
            {
                // Extract detailed intent info
                var intents = new List<Dictionary<string, object?>>();
                try
                {
                    if (e.Monster?.NextMove?.Intents != null)
                    {
                        foreach (var intent in e.Monster.NextMove.Intents)
                        {
                            var intentInfo = new Dictionary<string, object?>
                            {
                                ["type"] = intent.IntentType.ToString(),
                            };
                            // Get damage for attack intents
                            if (intent is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent atk && playerCreatures != null)
                            {
                                try
                                {
                                    // For multi-hit attacks, expose per-hit `damage` (matching the
                                    // game's intent description, which pairs GetSingleDamage with
                                    // Repeat) plus an explicit `total_damage`. Reporting the total in
                                    // `damage` while also reporting `hits` let clients compute
                                    // damage*hits and double-count incoming damage (#67).
                                    var hits = atk.Repeats;
                                    if (hits > 1)
                                    {
                                        intentInfo["damage"] = atk.GetSingleDamage(playerCreatures, e);
                                        intentInfo["hits"] = hits;
                                        intentInfo["total_damage"] = atk.GetTotalDamage(playerCreatures, e);
                                    }
                                    else
                                    {
                                        intentInfo["damage"] = atk.GetTotalDamage(playerCreatures, e);
                                    }
                                }
                                catch { }
                            }
                            if (playerCreatures != null && intent.HasIntentTip)
                                intentInfo["description"] = Plain(intent.GetHoverTip(playerCreatures, e).Description);
                            intents.Add(intentInfo);
                        }
                    }
                }
                catch { }

                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["id"] = e.Monster?.Id.Entry,
                    ["name"] = e.Name,
                    ["hp"] = e.CurrentHp,
                    ["max_hp"] = e.MaxHp,
                    ["block"] = e.Block,
                    ["intents"] = intents.Count > 0 ? intents : null,
                    ["intends_attack"] = e.Monster?.IntendsToAttack ?? false,
                    ["powers"] = Powers(e),
                };
            }).ToList() ?? new();

        var result = new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "combat_play",
            ["context"] = RunContext(),
            ["round"] = combatState?.RoundNumber ?? 0,
            ["energy"] = pcs?.Energy ?? 0,
            ["max_energy"] = pcs?.MaxEnergy ?? 0,
            ["hand"] = hand,
            ["enemies"] = enemies,
            ["player"] = PlayerSummary(player),
            ["player_powers"] = Powers(player.Creature),
            ["draw_pile_count"] = pcs?.DrawPile?.Cards?.Count ?? 0,
            ["discard_pile_count"] = pcs?.DiscardPile?.Cards?.Count ?? 0,
            ["exhaust_pile_count"] = pcs?.ExhaustPile?.Cards?.Count ?? 0,
        };

        // Character-specific mechanics
        try
        {
            // Defect: Orbs
            var orbQueue = pcs?.OrbQueue;
            if (orbQueue?.Orbs?.Count > 0)
            {
                result["orbs"] = orbQueue.Orbs.Select((orb, i) => new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["name"] = Text(orb.Title),
                    ["type"] = orb.GetType().Name.Replace("Orb", ""),
                    ["passive"] = (int)orb.PassiveVal,
                    ["evoke"] = (int)orb.EvokeVal,
                }).ToList();
                result["orb_slots"] = orbQueue.Capacity;
            }

            // Regent: Stars
            if (pcs != null && pcs.Stars >= 0 && player.Character?.Id.Entry == "REGENT")
            {
                result["stars"] = pcs.Stars;
            }

            // Necrobinder: Osty (minion)
            var osty = player.Osty;
            if (osty != null)
            {
                result["osty"] = new Dictionary<string, object?>
                {
                    ["name"] = osty.Name,
                    ["hp"] = osty.CurrentHp,
                    ["max_hp"] = osty.MaxHp,
                    ["block"] = osty.Block,
                    ["alive"] = osty.IsAlive,
                };
            }
            else if (player.Character?.Id.Entry == "NECROBINDER")
            {
                result["osty"] = new Dictionary<string, object?> { ["alive"] = false };
            }
        }
        catch (Exception ex)
        {
            Log($"Character-specific data: {ex.Message}");
        }

        return result;
    }

    private Dictionary<string, object?> DetectPostCombatState(Player player, CombatRoom combatRoom)
    {
        Log($"Post-combat: RoomType={combatRoom.RoomType}, IsPreFinished={combatRoom.IsPreFinished}");
        _syncCtx.Pump();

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
            {
                Log($"Final boss defeated (Act {_runState.CurrentActIndex + 1}), reporting victory");
                return GameOverState(true);
            }
            Log("Boss defeated, entering next act");
            try
            {
                RunManager.Instance.EnterNextAct().GetAwaiter().GetResult();
                _syncCtx.Pump();
                WaitForActionExecutor();
            }
            catch (Exception ex) { Log($"EnterNextAct: {ex.Message}"); }
            return DetectDecisionPoint();
        }

        // Normal → go to map
        ForceToMap();
        return MapSelectState();
    }

    private async Task CollectCombatRewards(Player player, CombatRoom combatRoom)
    {
        var set = new RewardsSet(player).WithRewardsFromRoom(combatRoom);
        await set.GenerateWithoutOffering();
        // Everything except cards is taken automatically, before the card choices are shown.
        foreach (var reward in set.Rewards.OrderBy(r => r is CardReward).ToList())
        {
            if (!await CanTakeReward(reward) || !await reward.SelectUnsynchronized())
                reward.OnSkipped();
        }
    }

    private Dictionary<string, object?> CardRewardState(Player player)
    {
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "card_reward",
            ["context"] = RunContext(),
            ["cards"] = _cardSelector.PendingRewardCards!.Select(r => r.Card).Select(IndexedCardInfo).ToList(),
            ["can_skip"] = _cardSelector.PendingSkip != null,
            ["alternatives"] = _cardSelector.PendingAlternatives.Select(a => new Dictionary<string, object?>
            {
                ["id"] = a.OptionId,
                ["name"] = Text(a.Title),
            }).ToList(),
            ["gold_earned"] = _runState!.CurrentRoom is CombatRoom ? player.Gold - _goldBeforeCombat : 0,
            ["player"] = PlayerSummary(player),
        };
    }

    private void ForceToMap()
    {
        try
        {
            RunManager.Instance.ProceedFromTerminalRewardsScreenAsync().GetAwaiter().GetResult();
            _syncCtx.Pump();
        }
        catch { }

        if (_runState?.CurrentRoom is not MapRoom)
        {
            try { RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult(); _syncCtx.Pump(); }
            catch (Exception ex) { Log($"ForceToMap: {ex.Message}"); }
        }
    }

    private Dictionary<string, object?> EventChoiceState(EventRoom eventRoom)
    {
        var localEvent = RunManager.Instance.EventSynchronizer?.GetLocalEvent();
        _syncCtx.Pump();

        // If event is finished, proceed to map
        if (localEvent == null || localEvent.IsFinished)
        {
            Log($"Event {localEvent?.GetType().Name ?? "null"} finished, proceeding");
            try
            {
                RunManager.Instance.ProceedFromTerminalRewardsScreenAsync().GetAwaiter().GetResult();
                _syncCtx.Pump();
            }
            catch { }
            // Force to map if still in event room
            if (_runState?.CurrentRoom is EventRoom)
            {
                try { RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult(); _syncCtx.Pump(); }
                catch { }
            }
            return _runState?.CurrentRoom is MapRoom ? MapSelectState() : DetectDecisionPoint();
        }

        var currentOptions = localEvent.CurrentOptions;
        if (currentOptions == null || currentOptions.Count == 0)
        {
            Log($"Event {localEvent.GetType().Name} has no options, auto-skipping");
            try { RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult(); _syncCtx.Pump(); }
            catch { }
            return MapSelectState();
        }

        var options = currentOptions
            .Select((opt, i) =>
            {
                localEvent.DynamicVars.AddTo(opt.Title);
                localEvent.DynamicVars.AddTo(opt.Description);
                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["title"] = Text(opt.Title),
                    ["description"] = Text(opt.Description),
                    ["text_key"] = opt.TextKey,
                    ["is_locked"] = opt.IsLocked,
                };
            }).ToList();

        if (localEvent.Description != null) localEvent.DynamicVars.AddTo(localEvent.Description);

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "event_choice",
            ["context"] = RunContext(),
            ["event_name"] = Text(localEvent.Title),
            ["description"] = localEvent.Description == null ? null : Text(localEvent.Description),
            ["options"] = options,
            ["player"] = PlayerSummary(_runState!.Players[0]),
        };
    }

    private Dictionary<string, object?> RestSiteState(RestSiteRoom restRoom)
    {
        var options = restRoom.Options;
        var player = _runState!.Players[0];

        if (options == null || options.Count == 0)
        {
            // Options empty = choice already made (synchronizer cleared them), go to map
            Log("Rest site: options empty, proceeding to map");
            ForceToMap();
            return MapSelectState();
        }

        var optionList = options.Select((opt, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["option_id"] = opt.OptionId,
            ["name"] = Text(opt.Title),
            ["description"] = Text(opt.Description),
            ["is_enabled"] = opt.IsEnabled,
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "rest_site",
            ["context"] = RunContext(),
            ["options"] = optionList,
            ["can_leave"] = CanLeave(restRoom),
            ["player"] = PlayerSummary(player),
        };
    }

    private Dictionary<string, object?> ShopState(MerchantRoom merchantRoom, Player player)
    {
        var inv = RunManager.Instance.MerchantSynchronizer.GetLocalInventory();
        if (inv == null) { ForceToMap(); return MapSelectState(); }

        var cards = inv.CharacterCardEntries.Concat(inv.ColorlessCardEntries)
            .Select((e, i) =>
            {
                // Sold entries have no card any more.
                var card = e.CreationResult?.Card;
                var info = card == null
                    ? new()
                    : CardInfo(card);
                // The shop entry's card can have uninitialized DynamicVars (#68), so read them from a clone.
                info["stats"] = card == null ? null : BaseStats(CloneAtLevel(card, card.CurrentUpgradeLevel));
                info["index"] = i;
                info["card_cost"] = card?.EnergyCost.GetResolved() ?? 0;
                info["after_upgrade"] = card == null ? null : GetUpgradedInfo(card);
                info["cost"] = e.Cost;
                info["is_stocked"] = e.IsStocked;
                info["on_sale"] = e.IsOnSale;
                return info;
            }).ToList();

        var relics = inv.RelicEntries.Select((e, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["id"] = e.Model?.Id.Entry,
            ["name"] = e.Model == null ? null : Text(e.Model.Title),
            ["description"] = e.Model == null ? null : Text(e.Model.DynamicDescription),
            ["cost"] = e.Cost,
            ["is_stocked"] = e.IsStocked,
        }).ToList();

        var potions = inv.PotionEntries.Select((e, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["id"] = e.Model?.Id.Entry,
            ["name"] = e.Model == null ? null : Text(e.Model.Title),
            ["description"] = e.Model == null ? null : Text(e.Model.DynamicDescription),
            ["cost"] = e.Cost,
            ["is_stocked"] = e.IsStocked,
        }).ToList();

        var removal = RunManager.Instance.MerchantSynchronizer.GetLocalInventory().CardRemovalEntry;

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "shop",
            ["context"] = RunContext(),
            ["cards"] = cards,
            ["relics"] = relics,
            ["potions"] = potions,
            ["card_removal_cost"] = removal?.Cost,
            ["player"] = PlayerSummary(player),
        };
    }

    private Dictionary<string, object?> TreasureState(TreasureRoom treasureRoom)
    {
        // Treasure rooms give relics via TreasureRoomRelicSynchronizer
        Log("Treasure room — collecting rewards");

        WaitForActionExecutor();
        _syncCtx.Pump();

        // TreasureRoom.EnterInternal opens a relic-picking session (BeginRelicPicking) that the
        // headless must drive, otherwise (a) no relic is ever awarded and (b) the session stays
        // open so the NEXT treasure room's BeginRelicPicking throws "relic picking session while
        // one was already occurring!" (issue #56). Auto-pick the first offered relic: PickRelicLocally
        // enqueues a PickRelicAction whose execution awards the relic and ends the session
        // (OnPicked -> EndRelicVoting). An empty offer is closed with CompleteWithNoRelics.
        try
        {
            var relicSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
            if (relicSync?.CurrentRelics != null)
            {
                // The actual relic grant normally lives in the UI node's RelicsAwarded handler
                // (RelicCmd.Obtain per result), which is absent in headless. Capture the awarded
                // results, then grant them ourselves after the pick resolves (granting inside the
                // event — mid action-execution — risks re-entrancy).
                List<MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult>? awarded = null;
                Action<List<MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult>, bool> capture = (r, _) => awarded = r;
                relicSync.RelicsAwarded += capture;
                try
                {
                    if (relicSync.CurrentRelics.Count > 0)
                    {
                        Log($"Auto-picking treasure relic 0 of {relicSync.CurrentRelics.Count}");
                        relicSync.PickRelicLocally(0);
                    }
                    else
                    {
                        relicSync.CompleteWithNoRelics();
                    }
                    _syncCtx.Pump();
                    WaitForActionExecutor();
                    _syncCtx.Pump();
                }
                finally { relicSync.RelicsAwarded -= capture; }

                if (awarded != null)
                {
                    foreach (var res in awarded)
                    {
                        if (res.relic != null && res.player != null)
                            RelicCmd.Obtain(res.relic.ToMutable(), res.player).GetAwaiter().GetResult();
                    }
                    _syncCtx.Pump();
                    WaitForActionExecutor();
                    _syncCtx.Pump();
                }
            }
        }
        catch (Exception ex) { Log($"Treasure relic pick: {ex.Message}"); }

        try
        {
            treasureRoom.DoNormalRewards().GetAwaiter().GetResult();
            _syncCtx.Pump();
            treasureRoom.DoExtraRewardsIfNeeded().GetAwaiter().GetResult();
            _syncCtx.Pump();
        }
        catch (Exception ex) { Log($"Treasure rewards: {ex.Message}"); }

        ForceToMap();
        return MapSelectState();
    }

    private Dictionary<string, object?> GameOverState(bool isVictory)
    {
        var player = _runState!.Players[0];
        var summary = PlayerSummary(player);
        // BUG-005: When player died, the engine resets HP to max. Use last known HP instead.
        if (!isVictory)
            summary["hp"] = _lastKnownHp > 0 ? 0 : (player.Creature?.CurrentHp ?? 0);
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "game_over",
            ["context"] = RunContext(),
            ["victory"] = isVictory,
            ["player"] = summary,
            ["act"] = _runState.CurrentActIndex + 1,
            ["floor"] = _runState.ActFloor,
        };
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

    private Dictionary<string, object?> PlayerSummary(Player player)
    {
        return new Dictionary<string, object?>
        {
            ["name"] = Text(player.Character.Title),
            ["hp"] = player.Creature?.CurrentHp ?? 0,
            ["max_hp"] = player.Creature?.MaxHp ?? 0,
            ["block"] = player.Creature?.Block ?? 0,
            ["gold"] = player.Gold,
            ["relics"] = player.Relics.Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id.Entry,
                ["name"] = Text(r.Title),
                ["description"] = Text(r.DynamicDescription),
            }).ToList(),
            ["potions"] = player.Potions.Select((p, i) =>
            {
                var info = PotionInfo(p);
                info["index"] = i;
                return info;
            }).ToList(),
            ["deck_size"] = player.Deck.Cards.Count,
            ["deck"] = player.Deck.Cards.Select(c =>
            {
                var info = CardInfo(c);
                info["after_upgrade"] = GetUpgradedInfo(c);
                return info;
            }).ToList(),
        };
    }

    /// <summary>Common context added to every decision point.</summary>
    private Dictionary<string, object?> RunContext()
    {
        if (_runState == null) return new();
        var ctx = new Dictionary<string, object?>
        {
            ["act"] = _runState.CurrentActIndex + 1,
            ["act_name"] = Text(_runState.Act.Title),
            ["floor"] = _runState.ActFloor,
            ["room_type"] = _runState.CurrentRoom?.RoomType.ToString(),
        };

        if (_runState.Act?.BossEncounter is { } boss)
            ctx["boss"] = new Dictionary<string, object?> { ["id"] = boss.Id.Entry, ["name"] = Text(boss.Title) };

        return ctx;
    }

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
        if (_runState?.Map == null)
            return Error("No map available");

        var map = _runState.Map;
        var rows = new List<List<Dictionary<string, object?>>>();
        var currentCoord = _runState.CurrentMapCoord;
        var visited = _runState.VisitedMapCoords;

        for (int row = 0; row < map.GetRowCount(); row++)
        {
            var rowNodes = new List<Dictionary<string, object?>>();
            foreach (var point in map.GetPointsInRow(row))
            {
                if (point == null) continue;
                var children = point.Children?.Select(ch => new Dictionary<string, object?>
                {
                    ["col"] = (int)ch.coord.col,
                    ["row"] = (int)ch.coord.row,
                }).ToList();

                var isVisited = visited?.Any(v => v.col == point.coord.col && v.row == point.coord.row) ?? false;
                var isCurrent = currentCoord.HasValue &&
                    currentCoord.Value.col == point.coord.col && currentCoord.Value.row == point.coord.row;

                rowNodes.Add(new Dictionary<string, object?>
                {
                    ["col"] = (int)point.coord.col,
                    ["row"] = (int)point.coord.row,
                    ["type"] = point.PointType.ToString(),
                    ["children"] = children,
                    ["visited"] = isVisited,
                    ["current"] = isCurrent,
                });
            }
            if (rowNodes.Count > 0)
                rows.Add(rowNodes);
        }

        // Boss node
        var bossNode = new Dictionary<string, object?>
        {
            ["col"] = (int)map.BossMapPoint.coord.col,
            ["row"] = (int)map.BossMapPoint.coord.row,
            ["type"] = map.BossMapPoint.PointType.ToString(),
        };

        if (_runState.Act?.BossEncounter is { } boss)
        {
            bossNode["id"] = boss.Id.Entry;
            bossNode["name"] = Text(boss.Title);
        }

        // Ascension 10 puts a second boss behind the first one in the final act.
        Dictionary<string, object?>? secondBossNode = null;
        if (map.SecondBossMapPoint is { } secondBoss)
        {
            var encounter = _runState.Act?.SecondBossEncounter;
            secondBossNode = new Dictionary<string, object?>
            {
                ["col"] = (int)secondBoss.coord.col,
                ["row"] = (int)secondBoss.coord.row,
                ["type"] = secondBoss.PointType.ToString(),
                ["id"] = encounter?.Id.Entry,
                ["name"] = encounter == null ? null : Text(encounter.Title),
            };
        }

        return new Dictionary<string, object?>
        {
            ["type"] = "map",
            ["context"] = RunContext(),
            ["rows"] = rows,
            ["boss"] = bossNode,
            ["second_boss"] = secondBossNode,
            ["current_coord"] = currentCoord.HasValue ? new Dictionary<string, object?>
            {
                ["col"] = (int)currentCoord.Value.col,
                ["row"] = (int)currentCoord.Value.row,
            } : null,
        };
    }
}

using Dofus.Game;
using Google.Protobuf;
using FighterInfo = Dofus.Game.ActorPositionInformation.Types.ActorInformation.Types.FightFighterInformation;
using Fields = System.Collections.Generic.Dictionary<string, object?>;

namespace A2B.Auralis;

/// <summary>
/// Tells SpBot's engine what the Dofus 3 server says, in the words the engine knows: the older game's message names and fields. Only what the
/// engine reads is told; everything else is left out. Values the protocol does not name for certain are marked "not seen yet".
/// </summary>
internal sealed class Translator
{
    private const long Forever = -1000;
    private long _me, _turn;
    private int _round;
    private Team? _team;
    private bool _toFight;
    private long _fightMap;

    /// <summary>The character played, once it is in the game.</summary>
    public long Me => _me;

    public IReadOnlyList<(string Name, Fields Fields)> Read(IMessage message)
    {
        var told = new List<(string, Fields)>();
        void Tell(string name, params (string Key, object? Value)[] fields) => told.Add((name, Obj(fields)));
        void FightMap()
        {
            if (_fightMap != 0)
            {
                Tell("CurrentMapMessage", ("mapId", _fightMap));
            }

            (_toFight, _fightMap) = (false, 0);
        }

        switch (message)
        {
            case CharacterSelectionEvent { Success.Character: { } mine }:
                _me = mine.Id;
                (_turn, _team, _toFight, _fightMap) = (0, null, false, 0);
                var about = mine.CharacterBasicInformation;
                Tell("CharacterSelectedSuccessMessage", ("infos", Obj(("id", mine.Id), ("name", about?.Name ?? string.Empty), ("level", (long)(about?.Level ?? 0)),
                    ("breed", (long)(about?.CharacterInformation?.Breed ?? 0)), ("sex", about?.CharacterInformation?.CharacterBaseInformation?.Gender == Gender.Female))));
                break;
            case CharacterLevelUpEvent up:
                Tell("CharacterLevelUpMessage", ("newLevel", (long)up.NewLevel));
                break;
            case SpellsEvent known:
                // "available" is not seen yet: when it is set on none, it does not say what it seems to.
                var spells = known.HumanSpells.Where(s => s.Grade > 0).ToList();
                var open = spells.Where(s => s.Available).ToList();
                Tell("SpellListMessage", ("spells", (open.Count > 0 ? open : spells).Select(Spell).ToList()));
                break;
            case CharacterCharacteristicsEvent { Stats: { } sheet }:
                Tell("CharacterStatsListMessage", ("stats", Obj(("characteristics", Stats(sheet.Characteristics)), ("kamas", sheet.Kamas), ("experience", sheet.Experience),
                    ("experienceLevelFloor", sheet.ExperienceLevelFloor), ("experienceNextLevelFloor", sheet.ExperienceNextLevelFloor))));
                break;
            case LifePointsRegenBeginEvent regen:
                Tell("LifePointsRegenBeginMessage", ("regenRate", (long)regen.RegenRate));
                break;

            case MapCurrentEvent map when _toFight:
                // Most fights are fought on a map of their own, named before the fight is: told once the fight has begun, or the engine would
                // take it for a map the character walked to.
                _fightMap = map.MapId;
                break;
            case MapCurrentEvent map:
                Tell("CurrentMapMessage", ("mapId", map.MapId));
                break;
            case MapComplementaryInformationEvent map:
                Tell("MapComplementaryInformationsDataMessage", ("mapId", map.MapId), ("subAreaId", (long)map.SubareaId), ("actors", map.Actors.Select(Actor).OfType<object?>().ToList()),
                    ("interactiveElements", map.InteractiveElements.Select(Element).ToList()), ("statedElements", map.StatedElements.Select(Stated).ToList()),
                    ("obstacles", map.Obstacles.Select(o => (object?)Obj(("obstacleCellId", (long)o.CellId), ("state", o.State == MapObstacle.Types.ObstacleState.ObstacleOpened ? 1L : 2L))).ToList()));
                break;
            case GameRolePlayShowActorsEvent shown:
                foreach (var actor in shown.Actors.Select(Actor).OfType<Fields>())
                {
                    Tell("GameRolePlayShowActorMessage", ("informations", actor));
                }

                break;
            case ContextRemoveElementEvent gone:
                Tell("GameContextRemoveElementMessage", ("id", gone.ElementId));
                break;
            case ContextRemoveElementsEvent gone:
                foreach (var id in gone.ElementIds)
                {
                    Tell("GameContextRemoveElementMessage", ("id", id));
                }

                break;
            case MapMovementEvent { Cells.Count: > 0 } walk:
                Tell("GameMapMovementMessage", ("actorId", walk.CharacterId), ("keyMovements", walk.Cells.Select(c => (object?)(long)c).ToList()));
                break;
            case MapMovementRefusedEvent stay:
                Tell("GameMapNoMovementMessage", ("cellX", (long)stay.CellX), ("cellY", (long)stay.CellY));
                break;
            case MapMovementConfirmResponse:
                Tell("BasicNoOperationMessage");
                break;
            case InteractiveElementUpdatedEvent { InteractiveElement: { } element }:
                Tell("InteractiveElementUpdatedMessage", ("interactiveElement", Element(element)));
                break;
            case StatedElementUpdatedEvent { StatedElement: { } element }:
                Tell("StatedElementUpdatedMessage", ("statedElement", Stated(element)));
                break;

            case NpcDialogQuestionEvent question:
                Tell("NpcDialogQuestionMessage", ("messageId", (long)question.MessageId), ("visibleReplies", question.VisibleReplies.Select(r => (object?)(long)r.ReplyId).ToList()));
                break;
            case DialogLeaveEvent:
                Tell("LeaveDialogMessage");
                break;
            case InteractiveUsedEvent use:
                Tell("InteractiveUsedMessage", ("entityId", use.EntityId), ("elemId", (long)use.ElementId), ("skillId", (long)use.SkillId), ("duration", (long)use.Duration), ("canMove", use.CanMove));
                break;
            case InteractiveUseEndedEvent use:
                // Which of the three is the element is not seen yet: its number is far above any skill's.
                Tell("InteractiveUseEndedMessage", ("elemId", (long)Math.Max(use.Unknown1, Math.Max(use.Unknown2, use.Unknown3))));
                break;
            case InteractiveUseErrorEvent use:
                Tell("InteractiveUseErrorMessage", ("elemId", (long)use.ElementId), ("skillInstanceUid", (long)use.SkillInstanceUid));
                break;
            case ZaapKnownListEvent zaaps:
                Tell("KnownZaapListMessage", ("destinations", zaaps.Destinations.Select(m => (object?)m).ToList()));
                break;
            case TeleportDestinationsEvent places:
                Tell("TeleportDestinationsMessage", ("type", (long)places.Type), ("destinations", places.Destinations.Select(d => (object?)Obj(("type", (long)d.Type), ("mapId", d.MapId), ("subAreaId", (long)d.SubareaId), ("level", (long)d.Level))).ToList()));
                break;
            case JobExperiencesUpdateEvent jobs:
                // The level is not said: level n begins at 10 x n x (n - 1) points.
                Tell("JobExperienceMultiUpdateMessage", ("experiencesUpdate", jobs.Experiences.Select(j => (object?)Obj(("jobId", (long)j.JobId), ("jobLevel", (long)Math.Round((1 + Math.Sqrt(1 + (0.4 * j.LevelFloor))) / 2)))).ToList()));
                break;

            case InventoryContentEvent bag:
                Tell("InventoryContentMessage", ("objects", bag.Objects.Where(o => o.Item is not null).Select(Thing).ToList()), ("kamas", bag.Kamas));
                break;
            case ObjectAddedEvent { Object.Item: not null } added:
                Tell("ObjectAddedMessage", ("object", Thing(added.Object)));
                break;
            case ObjectsAddedEvent added:
                Tell("ObjectsAddedMessage", ("object", added.Objects.Where(o => o.Item is not null).Select(Thing).ToList()));
                break;
            case ObjectQuantityEvent { Object: { } one }:
                Tell("ObjectQuantityMessage", ("objectUID", (long)one.Uid), ("quantity", (long)one.Quantity));
                break;
            case ObjectsQuantityEvent some:
                foreach (var one in some.Objects)
                {
                    Tell("ObjectQuantityMessage", ("objectUID", (long)one.Uid), ("quantity", (long)one.Quantity));
                }

                break;
            case ObjectDeletedEvent gone:
                Tell("ObjectDeletedMessage", ("objectUID", (long)gone.ObjectUid));
                break;
            case ObjectsDeletedEvent gone:
                foreach (var uid in gone.ObjectsUids)
                {
                    Tell("ObjectDeletedMessage", ("objectUID", (long)uid));
                }

                break;
            case InventoryWeightEvent weight:
                Tell("InventoryWeightMessage", ("inventoryWeight", (long)weight.Weight), ("weightMax", (long)weight.MaxWeight));
                break;
            case KamasUpdateEvent money:
                Tell("KamasUpdateMessage", ("kamasTotal", money.Quantity));
                break;

            case ContextCreationEvent context:
                _toFight = context.Context == ContextCreationEvent.Types.GameContext.Fight;
                _fightMap = 0;
                Tell("GameContextCreateMessage", ("context", context.Context == ContextCreationEvent.Types.GameContext.Fight ? 2L : 1L));
                break;
            case FightStartingEvent start:
                (_turn, _round, _team) = (0, 0, null);
                Tell("GameFightStartingMessage", ("fightType", (long)start.FightType), ("fightId", (long)start.FightId), ("attackerId", 0L), ("defenderId", 0L), ("containsBoss", start.ContainBoss));
                FightMap();
                break;
            case FightJoinEvent join:
                FightMap();
                Tell("GameFightJoinMessage", ("isFightStarted", join.IsFightStarted));
                break;
            case FightPlacementPossiblePositionsEvent { StartingPositions: { } cells } places:
                // The second list is the challengers' (team 0), the first the defenders'. The engine reads "challengers" as its own side.
                var (ours, theirs) = places.Team == Team.TeamChallenger ? (cells.Unknown2, cells.Unknown1) : (cells.Unknown1, cells.Unknown2);
                _team ??= places.Team;
                Tell("GameFightPlacementPossiblePositionsMessage", ("positionsForChallengers", ours.Select(c => (object?)(long)c).ToList()), ("positionsForDefenders", theirs.Select(c => (object?)(long)c).ToList()));
                break;
            case FightStartEvent:
                Tell("GameFightStartMessage");
                break;
            case FightFighterShowEvent { Information: { } one }:
                Tell("GameFightShowFighterMessage", ("informations", Fighter(one)));
                break;
            case FightFighterRefreshEvent { Information: { } one }:
                Tell("GameFightShowFighterMessage", ("informations", Fighter(one)));
                break;
            case FightSynchronizeEvent all:
                Tell("GameFightSynchronizeMessage", ("fighters", all.Fighters.Select(f => (object?)Fighter(f)).ToList()));
                break;
            case EntitiesDispositionEvent all:
                Tell("GameEntitiesDispositionMessage", ("dispositions", all.Dispositions.Select(d => (object?)Obj(("id", d.EntityId), ("cellId", (long)d.CellId), ("direction", (long)d.Direction))).ToList()));
                break;
            case FightNewRoundEvent round:
                _round = round.Round;
                Tell("GameFightNewRoundMessage", ("roundNumber", (long)round.Round));
                break;
            case FightNewWaveEvent wave:
                Tell("GameFightNewWaveMessage", ("id", (long)wave.WaveCount), ("teamId", (long)wave.Team), ("nbTurnBeforeNextWave", (long)wave.TurnCountBeforeNextWave));
                break;
            case FightTurnEvent turn:
                // No message says that a turn is over: the next one's start does.
                if (_turn != 0)
                {
                    Tell("GameFightTurnEndMessage", ("id", _turn));
                }

                _turn = turn.CharacterId;
                Tell("GameFightTurnStartMessage", ("id", turn.CharacterId), ("waitTime", (long)turn.RemainingTime));
                break;
            case FightTurnStartPlayingEvent:
                Tell("GameFightTurnStartPlayingMessage");
                break;
            case FightRefreshCharacterStatsEvent { Stats: { } stats } refresh:
                Tell("RefreshCharacterStatsMessage", ("fighterId", refresh.FighterId), ("stats", FightStats(stats)));
                break;
            case SequenceEndEvent end:
                Tell("SequenceEndMessage", ("actionId", (long)end.ActionId), ("authorId", end.AuthorId), ("sequenceType", (long)end.SequenceType));
                break;
            case FightSlaveControlEvent slave:
                Tell("SlaveSwitchContextMessage", ("masterId", slave.ControllerId), ("slaveId", slave.SlaveId), ("slaveSpells", slave.SpellItems.Where(s => s.Grade > 0).Select(Spell).ToList()));
                break;
            case FightBoostAddEvent { FightRemovableEffectExtendedInformation: { Effect: { } effect } given }:
                Tell("GameActionFightDispellableEffectMessage", ("actionId", (long)given.ActionId), ("sourceId", given.SourceId), ("effect", Boost(given.ActionId, effect)));
                break;
            case FightBoostRemoveEvent over:
                Tell("GameActionFightDispellEffectMessage", ("sourceId", 0L), ("targetId", over.EntityId), ("boostUID", (long)over.BuffId));
                break;
            case FightEndEvent end:
                _turn = 0;
                Tell("GameFightEndMessage", ("duration", end.Duration), ("results", end.Results.Select(Result).ToList()));
                break;
            case GameActionFightEvent action:
                Act(action, Tell);
                break;
            default:
                break;
        }

        return told;
    }

    /// <summary>What the player does in the client, for the engine to follow: walks above all, which it waits to see confirmed. Null for the rest.</summary>
    public static (string Name, Fields Fields)? Client(IMessage message) => message switch
    {
        MapMovementRequest => ("GameMapMovementRequestMessage", Obj(("keyMovements", new List<object?>()))),
        MapMovementConfirmRequest => ("GameMapMovementConfirmMessage", []),
        MapMovementCancelRequest stop => ("GameMapMovementCancelMessage", Obj(("cellId", (long)stop.CellId))),
        MapChangeRequest go => ("ChangeMapMessage", Obj(("mapId", (double)go.MapId), ("autopilot", go.AutoPilot))),
        InteractiveUseRequest use => ("InteractiveUseRequestMessage", Obj(("elemId", (long)use.ElementId), ("skillInstanceUid", (long)use.SkillInstanceUid))),
        AttackMonsterRequest attack => ("GameRolePlayAttackMonsterRequestMessage", Obj(("monsterGroupId", (double)attack.MonsterGroupId))),
        NpcGenericActionRequest talk => ("NpcGenericActionRequestMessage", Obj(("npcId", (long)talk.NpcActorId), ("npcActionId", (long)talk.NpcActionId), ("npcMapId", (double)talk.NpcMapId))),
        NpcDialogReplyRequest said => ("NpcDialogReplyMessage", Obj(("replyId", (long)said.ReplyId))),
        _ => null,
    };

    private delegate void Teller(string name, params (string Key, object? Value)[] fields);

    private void Act(GameActionFightEvent action, Teller tell)
    {
        void Tell(string name, params (string Key, object? Value)[] fields) => tell(name, [("actionId", (long)action.ActionId), ("sourceId", action.SourceId), .. fields]);
        void Moved(long who, int cell) => Tell("GameActionFightTeleportOnSameMapMessage", ("targetId", who), ("cellId", (long)cell));
        switch (action.ActionCase)
        {
            case GameActionFightEvent.ActionOneofCase.LifePointsLost:
                var lost = action.LifePointsLost;
                (string, object?)[] loss = [("targetId", lost.TargetId), ("loss", (long)lost.Loss), ("permanentDamages", (long)lost.PermanentLoss), ("elementId", (long)lost.Element)];
                if (lost.ShieldLoss != 0)
                {
                    Tell("GameActionFightLifeAndShieldPointsLostMessage", [.. loss, ("shieldLoss", (long)lost.ShieldLoss)]);
                }
                else
                {
                    Tell("GameActionFightLifePointsLostMessage", loss);
                }

                break;
            case GameActionFightEvent.ActionOneofCase.LifePointsGain:
                Tell("GameActionFightLifePointsGainMessage", ("targetId", action.LifePointsGain.TargetId), ("delta", (long)action.LifePointsGain.Delta));
                break;
            case GameActionFightEvent.ActionOneofCase.PointsVariation:
                Tell("GameActionFightPointsVariationMessage", ("targetId", action.PointsVariation.TargetId), ("delta", (long)action.PointsVariation.Delta));
                break;
            case GameActionFightEvent.ActionOneofCase.Death:
                Tell("GameActionFightDeathMessage", ("targetId", action.Death.TargetId));
                break;
            case GameActionFightEvent.ActionOneofCase.Slide:
                Tell("GameActionFightSlideMessage", ("targetId", action.Slide.TargetId), ("startCellId", (long)action.Slide.FromCell), ("endCellId", (long)action.Slide.ToCell));
                break;
            case GameActionFightEvent.ActionOneofCase.TeleportOnSameMap:
                Moved(action.TeleportOnSameMap.TargetId, action.TeleportOnSameMap.Cell);
                break;
            case GameActionFightEvent.ActionOneofCase.CarryCharacter:
                Moved(action.CarryCharacter.TargetId, action.CarryCharacter.Cell);
                break;
            case GameActionFightEvent.ActionOneofCase.ThrowCharacter:
                Moved(action.ThrowCharacter.TargetId, action.ThrowCharacter.Cell);
                break;
            case GameActionFightEvent.ActionOneofCase.DropCharacter:
                Moved(action.DropCharacter.TargetId, action.DropCharacter.Cell);
                break;
            case GameActionFightEvent.ActionOneofCase.ExchangePositions:
                var swap = action.ExchangePositions;
                Tell("GameActionFightExchangePositionsMessage", ("targetId", swap.TargetId), ("casterCellId", (long)swap.CasterCellId), ("targetCellId", (long)swap.TargetCellId));
                break;
            case GameActionFightEvent.ActionOneofCase.TargetedAbility when action.TargetedAbility.SpellCast is { } cast:
                // The older game counts the critical from 1: 1 an ordinary hit, 2 a critical one.
                var ability = action.TargetedAbility;
                Tell("GameActionFightSpellCastMessage", ("targetId", ability.TargetId), ("destinationCellId", (long)ability.DestinationCell), ("critical", (long)ability.Critical + 1),
                    ("silentCast", ability.SilentCast), ("spellId", (long)cast.SpellId), ("spellLevel", 0L));
                break;
            case GameActionFightEvent.ActionOneofCase.Summons:
                var summons = action.Summons.SummonsByActor?.Summons.Select(s => (object?)Fighter(s)).ToList()
                    ?? action.Summons.SummonsByContextInformation?.Summons.SelectMany(kind => kind.Summons.Where(s => s.Position is not null).Select(s => (object?)Summon(kind.SpawnInformation, kind.Characteristics, s))).ToList() ?? [];
                Tell("GameActionFightSummonMessage", ("summons", summons));
                break;
            case GameActionFightEvent.ActionOneofCase.MarkCells when action.MarkCells.Mark is { } mark:
                Tell("GameActionFightMarkCellsMessage", ("mark", Mark(mark)));
                break;
            case GameActionFightEvent.ActionOneofCase.UnmarkCells:
                Tell("GameActionFightUnmarkCellsMessage", ("markId", (long)action.UnmarkCells.MarkId));
                break;
            case GameActionFightEvent.ActionOneofCase.EffectRemove when action.EffectRemove.ContentCase == GameActionFightEvent.Types.EffectRemove.ContentOneofCase.BuffId:
                Tell("GameActionFightDispellEffectMessage", ("targetId", action.EffectRemove.EntityId), ("boostUID", (long)action.EffectRemove.BuffId));
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// A mark's cells: three numbers whose meaning is not seen yet. The largest is taken for the cell (or the mark's own cell when it is among
    /// them), and the largest of the others that makes sense for the size.
    /// </summary>
    private static Fields Mark(FightMark mark) => Obj(("markAuthorId", mark.AuthorId), ("markTeamId", (long)mark.Team), ("markSpellId", (long)mark.SourceSpellId), ("markSpellLevel", (long)mark.SourceSpellGrade),
        ("markId", (long)mark.MarkId), ("markType", (long)mark.MarkTypeValue), ("active", mark.Active),
        ("cells", mark.Cells.Select(c =>
        {
            int[] numbers = [c.Unknown1, c.Unknown2, c.Unknown3];
            var cell = mark.Cells.Count == 1 && numbers.Contains(mark.MainCellId) ? mark.MainCellId : numbers.Max();
            var size = numbers.Where(n => n != cell && n is > 0 and <= 20).DefaultIfEmpty(0).Max();
            return (object?)Obj(("cellId", (long)cell), ("zoneSize", (long)size), ("cellColor", 0L), ("cellsType", (long)c.CellsType));
        }).ToList()));

    private Fields Boost(int action, FightRemovableEffect effect)
    {
        // The turns left: from the round it ends in. The value is the first number given (a state's number for 950 and 952).
        var turns = effect.End is { Round: > 0 } end && _round > 0 ? Math.Max(1, end.Round - _round) : Forever;
        long value = effect.Parameter0 != 0 ? effect.Parameter0 : effect.Parameter2 != 0 ? effect.Parameter2 : effect.Parameter1;
        var fields = Obj(("$type", action == 950 ? "FightTemporaryBoostStateEffect" : "FightTemporaryBoostEffect"), ("uid", (long)effect.BuffId), ("targetId", effect.TargetId), ("turnDuration", turns),
            ("dispelable", (long)effect.DissipationState + 1), ("spellId", (long)effect.SpellId), ("effectId", (long)action), ("parentBoostUid", 0L), ("delta", value));
        if (action is 950 or 952)
        {
            fields["stateId"] = value;
        }

        return fields;
    }

    private static object? Thing(ObjectItemInventory o) => Obj(("position", (long)o.Position), ("objectGID", (long)o.Item.ItemId), ("objectUID", (long)o.Item.Uid), ("quantity", (long)o.Item.Quantity), ("effects", new List<object?>()));

    private static object? Spell(SpellItem s) => Obj(("spellId", (long)s.SpellId), ("spellLevel", (long)s.Grade));

    private static object? Element(InteractiveElement e)
    {
        static List<object?> Skills(IEnumerable<InteractiveElement.Types.InteractiveElementSkill> all) => all.Select(s => (object?)Obj(("skillId", (long)s.SkillId), ("skillInstanceUid", (long)s.SkillInstanceUid))).ToList();
        return Obj(("elementId", (long)e.ElementId), ("elementTypeId", (long)e.ElementTypeId), ("enabledSkills", Skills(e.EnabledSkills)), ("disabledSkills", Skills(e.DisabledSkills)), ("onCurrentMap", e.OnCurrentMap));
    }

    private static object? Stated(StatedElement e) => Obj(("elementId", (long)e.ElementId), ("elementCellId", (long)e.CellId), ("elementState", (long)e.State), ("onCurrentMap", e.OnCurrentMap));

    private static Fields Disposition(EntityDisposition? at) => Obj(("cellId", (long)(at?.CellId ?? -1)), ("direction", (long)(at?.Direction ?? 0)));

    /// <summary>Somebody on the map; null when it stands nowhere.</summary>
    private static Fields? Actor(ActorPositionInformation actor)
    {
        if (actor.Disposition is null)
        {
            return null;
        }

        var play = actor.ActorInformationValue?.RolePlayActor;
        var fields = Obj(("contextualId", actor.ActorId), ("disposition", Disposition(actor.Disposition)));
        if (play?.MonsterGroupActor is { } group)
        {
            fields["$type"] = "GameRolePlayGroupMonsterInformations";
            if (group.Identification is { MainCreature: { } chief } known)
            {
                fields["staticInfos"] = Obj(("mainCreatureLightInfos", Monster(chief)), ("underlings", known.Underlings.Select(m => (object?)Monster(m)).ToList()));
            }
        }
        else if (play?.NpcActor is { } npc)
        {
            fields["$type"] = "GameRolePlayNpcInformations";
            fields["npcId"] = (long)npc.NpcId;
        }
        else
        {
            fields["$type"] = play?.NamedActor is not null ? "GameRolePlayCharacterInformations" : "GameRolePlayActorInformations";
        }

        return fields;
    }

    private static Fields Monster(MonsterInGroupInformation m) => Obj(("genericId", (long)m.MonsterId), ("grade", (long)m.Grade), ("level", (long)m.Level));

    private Fields Fighter(ActorPositionInformation actor)
    {
        var info = actor.ActorInformationValue?.Fighter ?? actor.ActorInformationValue?.FightFighterInformation;
        var spawn = info?.SpawnInformation;
        if (actor.ActorId == _me && spawn is not null)
        {
            _team = spawn.Team;
        }

        var fields = Obj(("$type", Kind(actor.ActorId, info, spawn?.Team)), ("contextualId", actor.ActorId), ("disposition", Disposition(actor.Disposition ?? spawn?.Position?.Disposition)),
            ("spawnInfo", Obj(("teamId", (long)(spawn?.Team ?? Team.TeamChallenger)), ("alive", spawn?.Alive ?? true))), ("wave", (long)(info?.Wave ?? 0)));
        if (info?.Stats is { } stats)
        {
            fields["stats"] = FightStats(stats);
        }

        if (info?.AiFighter?.MonsterFighterInformation is { } monster)
        {
            fields["creatureGenericId"] = (long)monster.MonsterId;
            fields["creatureGrade"] = (long)monster.Grade;
            fields["creatureLevel"] = (long)monster.Level;
        }

        if (info?.NamedFighter is { } named)
        {
            fields["name"] = named.Name;
        }

        return fields;
    }

    /// <summary>What the engine takes for an enemy has "Monster" in its name: a summon of our own side never does.</summary>
    private string Kind(long id, FighterInfo? info, Team? team) =>
        id > 0 || info?.NamedFighter is not null ? "GameFightCharacterInformations"
        : _team is { } mine && team == mine ? "GameFightSummonInformations"
        : "GameFightMonsterInformations";

    private Fields Summon(EntitySpawnInformation? about, FightCharacteristics? stats, SpawnInformation spawn)
    {
        var fields = Obj(("$type", Kind(spawn.Position.ActorId, null, spawn.Team)), ("contextualId", spawn.Position.ActorId), ("disposition", Disposition(spawn.Position.Disposition)),
            ("spawnInfo", Obj(("teamId", (long)spawn.Team), ("alive", spawn.Alive))));
        if (about?.Monster is { } monster)
        {
            fields["creatureGenericId"] = (long)monster.MonsterGid;
        }

        if (stats is not null)
        {
            fields["stats"] = FightStats(stats);
        }

        return fields;
    }

    private static Fields FightStats(FightCharacteristics stats) => Obj(("summoned", stats.Summoned), ("summoner", stats.Summoner), ("invisibilityState", (long)stats.InvisibilityState),
        ("characteristics", Obj(("characteristics", Stats(stats.Characteristics)))));

    private static List<object?> Stats(IEnumerable<CharacterCharacteristic> all) => all.Select(c => (object?)(c.CharacterCharacteristicCase switch
    {
        CharacterCharacteristic.CharacterCharacteristicOneofCase.Usable => Parts(c.CharacteristicId, c.Usable.BaseValue, c.Usable.AdditionalValue, c.Usable.EquipmentValue, c.Usable.AlignmentValue, c.Usable.ContextValue + c.Usable.TemporaryValue, c.Usable.UsedValue),
        CharacterCharacteristic.CharacterCharacteristicOneofCase.Detailed => Parts(c.CharacteristicId, c.Detailed.BaseValue, c.Detailed.AdditionalValue, c.Detailed.EquipmentValue, c.Detailed.AlignmentValue, c.Detailed.ContextValue + c.Detailed.TemporaryValue, null),
        _ => Obj(("characteristicId", (long)c.CharacteristicId), ("total", c.Value?.Total ?? 0L)),
    })).ToList();

    private static Fields Parts(int id, long own, long added, long gear, long alignment, long context, long? used)
    {
        var fields = Obj(("characteristicId", (long)id), ("base", own), ("additional", added), ("objectsAndMountBonus", gear), ("alignGiftBonus", alignment), ("contextModif", context));
        if (used is { } spent)
        {
            fields["used"] = spent;
        }

        return fields;
    }

    private static object? Result(FightResultListEntry one)
    {
        var who = one.FighterListEntryValue;
        var gains = (who?.PlayerListEntry?.Additionals ?? []).Where(a => a.ExperienceData is not null).Select(a => a.ExperienceData)
            .Select(x => (object?)Obj(("$type", "FightResultExperienceData"), ("experience", x.Experience), ("showExperience", x.Experience > 0), ("experienceLevelFloor", x.LevelFloor), ("showExperienceLevelFloor", x.NextLevelFloor > 0),
                ("experienceNextLevelFloor", x.NextLevelFloor), ("showExperienceNextLevelFloor", x.NextLevelFloor > 0), ("experienceFightDelta", x.Gained))).ToList();
        var loot = (one.Rewards?.FightLoots ?? []).SelectMany(l => l.Objects).Select(o => (object?)Obj(("objectId", (long)o.ItemId), ("quantity", (long)o.Quantity))).ToList();
        return Obj(("$type", "FightResultPlayerListEntry"), ("id", who?.FighterId ?? 0), ("alive", who?.Alive ?? false), ("outcome", (long)one.Outcome), ("level", (long)(who?.PlayerListEntry?.Level ?? 0)),
            ("additional", gains), ("rewards", Obj(("kamas", one.Rewards?.Kamas ?? 0), ("objects", loot))));
    }

    private static Fields Obj(params (string Key, object? Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value);
}

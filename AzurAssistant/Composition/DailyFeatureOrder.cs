using System.IO;
using AzurAssistant.Runtime;

namespace AzurAssistant.Composition;

public sealed record DailyFeatureChoice(string Id, string Name, Func<AssistantSettings, bool> Selected,
    Func<AssistantSettings, bool, AssistantSettings> SetSelected);

public static class DailyFeatureOrder
{
    public static IReadOnlyList<DailyFeatureChoice> Choices { get; } = Array.AsReadOnly<DailyFeatureChoice>([
        new("claim-mail", "领取邮件", s => s.ClaimMail, (s, v) => s with { ClaimMail = v }),
        new("shop", "商城", s => s.Shop, (s, v) => s with { Shop = v }),
        new("home-center", "家园中枢", s => s.HomeCenter, (s, v) => s with { HomeCenter = v }),
        new("character-gift", "角色送礼", s => s.CharacterGift, (s, v) => s with { CharacterGift = v }),
        new("ancestral-war-song", "祖灵战歌【限时】", s => s.AncestralWarSong, (s, v) => s with { AncestralWarSong = v }),
        new("claim-activity", "日常周常领取", s => s.ClaimActivity, (s, v) => s with { ClaimActivity = v }),
        new("claim-battle-pass", "通行证领取", s => s.ClaimBattlePass, (s, v) => s with { ClaimBattlePass = v }),
        new("weekly-echoes", "往厄残影", s => s.WeeklyEchoes, (s, v) => s with { WeeklyEchoes = v }),
        new("daily-commissions", "日常委托", s => s.DailyCommissions, (s, v) => s with { DailyCommissions = v }),
        new("crisis-raids", "危机讨伐", s => s.CrisisRaids, (s, v) => s with { CrisisRaids = v }),
        new("story-commissions", "主线委托", s => s.StoryCommissions, (s, v) => s with { StoryCommissions = v })]);

    public static IReadOnlyList<DailyFeatureChoice> Resolve(string order)
    {
        var ids = order.Length == 0 ? [] : order.Split(',');
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Any(id => !Choices.Any(c => c.Id == id)))
            throw new InvalidDataException("一条龙顺序包含重复或未支持的任务ID。");
        var ordered = ids.Select(id => Choices.Single(c => c.Id == id)).ToList();
        var mail = Array.IndexOf(ids, "claim-mail");
        if (mail >= 0 && !ids.Contains("shop"))
            ordered.Insert(mail + 1, Choices.Single(c => c.Id == "shop"));
        ordered.AddRange(Choices.Where(c => !ordered.Contains(c)));
        if (!ids.Contains("ancestral-war-song"))
        {
            var song = Choices.Single(c => c.Id == "ancestral-war-song");
            ordered.Remove(song);
            ordered.Insert(ordered.FindIndex(c => c.Id == "claim-activity"), song);
        }
        return ordered;
    }
}

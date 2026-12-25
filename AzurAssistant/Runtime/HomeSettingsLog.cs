namespace AzurAssistant.Runtime;

internal static class HomeSettingsLog
{
    public static string Describe(AssistantSettings settings)
    {
        var disabledBuildings = Join(settings.HomeDisabledBuildings);
        var disabledRecipes = Join(settings.HomeDisabledRecipes);
        return "家园开关："
            + $"餐桌={On(settings.HomeDining)}（只做波波饼={On(settings.HomeCakesOnly)}），"
            + $"孵化={On(settings.HomeHatchery)}（收取={On(settings.HomeCollectHatched)}，开始={On(settings.HomeStartHatching)}），"
            + "孵化词条=" + AzurAssistant.Features.HomeCenter.HatchEggFilterOptions
                .From(settings.HomeHatchTraitQuality, settings.HomeHatchTraitSunburst, settings.HomeHatchTraitShine,
                    settings.HomeHatchExcludeNoTrait, settings.HomeHatchSpecialSmooth, settings.HomeHatchSpecialEverglow,
                    settings.HomeHatchSpecialDawn)
                .Describe() + "，"
            + $"添种={On(settings.HomeAddSeeds)}，买种={On(settings.HomeBuySeeds)}，"
            + $"制作材料={On(settings.HomeCraftMaterials)}，制作食物={On(settings.HomeCraftFood)}，制作商品={On(settings.HomeCraftGoods)}，"
            + $"家园中枢总开关={On(settings.HomeCenter)}，"
            + $"禁用建筑={disabledBuildings}，未勾选配方={disabledRecipes}";
    }

    public static string On(bool value) => value ? "开" : "关";

    public static string Join(IReadOnlyList<string>? values)
        => values is null || values.Count == 0 ? "无" : string.Join("、", values);
}

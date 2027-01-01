using AzurAssistant.Features.HomeCenter;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    private void SetHatchTrait(HatchTraitType type, HatchTraitRequirement requirement)
    {
        var stored = HatchTraitRequirements.ToStored(requirement);
        var next = type switch
        {
            HatchTraitType.Quality => Settings with { HomeHatchTraitQuality = stored },
            HatchTraitType.Sunburst => Settings with { HomeHatchTraitSunburst = stored },
            _ => Settings with { HomeHatchTraitShine = stored }
        };
        if (next == Settings) return;
        SaveSettings(next);
    }

    private bool HatchTraitIs(HatchTraitType type, HatchTraitRequirement requirement) =>
        HatchTraitRequirements.FromStored(type switch
        {
            HatchTraitType.Quality => Settings.HomeHatchTraitQuality,
            HatchTraitType.Sunburst => Settings.HomeHatchTraitSunburst,
            _ => Settings.HomeHatchTraitShine
        }) == requirement;

    public bool HatchQualityUnlimited
    {
        get => HatchTraitIs(HatchTraitType.Quality, HatchTraitRequirement.Unlimited);
        set { if (value) SetHatchTrait(HatchTraitType.Quality, HatchTraitRequirement.Unlimited); }
    }

    public bool HatchQualityProbability
    {
        get => HatchTraitIs(HatchTraitType.Quality, HatchTraitRequirement.Probability);
        set { if (value) SetHatchTrait(HatchTraitType.Quality, HatchTraitRequirement.Probability); }
    }

    public bool HatchQualityCertain
    {
        get => HatchTraitIs(HatchTraitType.Quality, HatchTraitRequirement.Certain);
        set { if (value) SetHatchTrait(HatchTraitType.Quality, HatchTraitRequirement.Certain); }
    }

    public bool HatchQualityNone
    {
        get => HatchTraitIs(HatchTraitType.Quality, HatchTraitRequirement.None);
        set { if (value) SetHatchTrait(HatchTraitType.Quality, HatchTraitRequirement.None); }
    }

    public bool HatchSunburstUnlimited
    {
        get => HatchTraitIs(HatchTraitType.Sunburst, HatchTraitRequirement.Unlimited);
        set { if (value) SetHatchTrait(HatchTraitType.Sunburst, HatchTraitRequirement.Unlimited); }
    }

    public bool HatchSunburstProbability
    {
        get => HatchTraitIs(HatchTraitType.Sunburst, HatchTraitRequirement.Probability);
        set { if (value) SetHatchTrait(HatchTraitType.Sunburst, HatchTraitRequirement.Probability); }
    }

    public bool HatchSunburstCertain
    {
        get => HatchTraitIs(HatchTraitType.Sunburst, HatchTraitRequirement.Certain);
        set { if (value) SetHatchTrait(HatchTraitType.Sunburst, HatchTraitRequirement.Certain); }
    }

    public bool HatchSunburstNone
    {
        get => HatchTraitIs(HatchTraitType.Sunburst, HatchTraitRequirement.None);
        set { if (value) SetHatchTrait(HatchTraitType.Sunburst, HatchTraitRequirement.None); }
    }

    public bool HatchShineUnlimited
    {
        get => HatchTraitIs(HatchTraitType.Shine, HatchTraitRequirement.Unlimited);
        set { if (value) SetHatchTrait(HatchTraitType.Shine, HatchTraitRequirement.Unlimited); }
    }

    public bool HatchShineProbability
    {
        get => HatchTraitIs(HatchTraitType.Shine, HatchTraitRequirement.Probability);
        set { if (value) SetHatchTrait(HatchTraitType.Shine, HatchTraitRequirement.Probability); }
    }

    public bool HatchShineCertain
    {
        get => HatchTraitIs(HatchTraitType.Shine, HatchTraitRequirement.Certain);
        set { if (value) SetHatchTrait(HatchTraitType.Shine, HatchTraitRequirement.Certain); }
    }

    public bool HatchShineNone
    {
        get => HatchTraitIs(HatchTraitType.Shine, HatchTraitRequirement.None);
        set { if (value) SetHatchTrait(HatchTraitType.Shine, HatchTraitRequirement.None); }
    }

    public bool HomeHatchExcludeNoTrait
    {
        get => Settings.HomeHatchExcludeNoTrait;
        set { if (Settings.HomeHatchExcludeNoTrait != value) SaveSettings(Settings with { HomeHatchExcludeNoTrait = value }); }
    }

    public bool HomeHatchSpecialSmooth
    {
        get => Settings.HomeHatchSpecialSmooth;
        set { if (Settings.HomeHatchSpecialSmooth != value) SaveSettings(Settings with { HomeHatchSpecialSmooth = value }); }
    }

    public bool HomeHatchSpecialEverglow
    {
        get => Settings.HomeHatchSpecialEverglow;
        set { if (Settings.HomeHatchSpecialEverglow != value) SaveSettings(Settings with { HomeHatchSpecialEverglow = value }); }
    }

    public bool HomeHatchSpecialDawn
    {
        get => Settings.HomeHatchSpecialDawn;
        set { if (Settings.HomeHatchSpecialDawn != value) SaveSettings(Settings with { HomeHatchSpecialDawn = value }); }
    }
}

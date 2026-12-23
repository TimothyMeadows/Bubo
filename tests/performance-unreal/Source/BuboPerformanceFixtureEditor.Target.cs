using UnrealBuildTool;

public class BuboPerformanceFixtureEditorTarget : TargetRules
{
    public BuboPerformanceFixtureEditorTarget(TargetInfo Target) : base(Target)
    {
        Type = TargetType.Editor;
        DefaultBuildSettings = BuildSettingsVersion.V5;
        IncludeOrderVersion = EngineIncludeOrderVersion.Unreal5_6;
        ExtraModuleNames.Add("BuboPerformanceFixture");
    }
}

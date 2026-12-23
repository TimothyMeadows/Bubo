using UnrealBuildTool;

public class BuboPerformanceFixture : ModuleRules
{
    public BuboPerformanceFixture(ReadOnlyTargetRules Target) : base(Target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        bUseUnity = false;
        PrivateDependencyModuleNames.AddRange(new[] { "Core", "CoreUObject", "Engine", "Json" });
        if (Target.bBuildEditor || Target.Platform == UnrealTargetPlatform.Win64)
        {
            AddEngineThirdPartyPrivateStaticDependencies(Target, "OpenSSL");
        }
    }
}

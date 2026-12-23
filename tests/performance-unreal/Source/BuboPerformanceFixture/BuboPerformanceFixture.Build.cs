using UnrealBuildTool;

public class BuboPerformanceFixture : ModuleRules
{
    public BuboPerformanceFixture(ReadOnlyTargetRules Target) : base(Target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        PrivateDependencyModuleNames.AddRange(new[] { "Core", "CoreUObject", "Engine", "Json" });
        if (Target.bBuildEditor)
        {
            AddEngineThirdPartyPrivateStaticDependencies(Target, "OpenSSL");
        }
    }
}

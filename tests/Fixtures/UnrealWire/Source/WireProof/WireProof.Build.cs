using UnrealBuildTool;

/// <summary>Compiles the generated endpoints and their wire contract checks in the editor.</summary>
public class WireProof : ModuleRules
{
    /// <summary>Exposes the runtime dependencies used by public generated headers.</summary>
    /// <param name="target">The editor target containing this fixture.</param>
    public WireProof(ReadOnlyTargetRules target) : base(target)
    {
        PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
        PublicDependencyModuleNames.AddRange(new[] { "Core", "CoreUObject", "Engine", "ValIO", "HTTP", "Json", "JsonUtilities" });
    }
}

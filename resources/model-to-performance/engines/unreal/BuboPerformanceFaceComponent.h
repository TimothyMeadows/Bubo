#pragma once

#include "CoreMinimal.h"
#include "Components/ActorComponent.h"
#include "BuboPerformanceFaceComponent.generated.h"

class USkeletalMesh;
class USkeletalMeshComponent;

struct FBuboPerformanceFaceRoute
{
    FString Id;
    FString SourceNodeName;
    FString SourceTargetName;
    int32 SourceNode = INDEX_NONE;
    int32 SourcePrimitive = INDEX_NONE;
    int32 SourceTarget = INDEX_NONE;
    FName ImportedTarget;
    FQuat ImportedBoneRest = FQuat::Identity;
    FQuat AxialBasis = FQuat::Identity;
};

// Assign this component to the actor that owns the verified skeletal mesh instance.
UCLASS(ClassGroup=(Animation), meta=(BlueprintSpawnableComponent))
class UBuboPerformanceFaceComponent : public UActorComponent
{
    GENERATED_BODY()

public:
    // The verifier compares these exact bytes with the host's recorded conversion digest.
    bool BindCurves(TConstArrayView<uint8> Converted, TFunctionRef<bool(TConstArrayView<uint8>)> VerifyConverted,
                    const FString& PackageSha256, const FString& RigFingerprint, const FString& Clip,
                    USkeletalMeshComponent* Target, USkeletalMesh* ImportedMesh,
                    TConstArrayView<FBuboPerformanceFaceRoute> Routes, FString& Error);

    UFUNCTION(BlueprintCallable, Category="Bubo Performance")
    bool ApplyAtSample(int64 Sample);

    // Read on the game thread, then copy the result into the AnimInstance's animation graph inputs.
    UFUNCTION(BlueprintCallable, Category="Bubo Performance")
    bool GetFaceBoneRotation(FName Bone, FRotator& LocalRotation) const;

    UFUNCTION(BlueprintCallable, Category="Bubo Performance")
    void ResetFace();

    UFUNCTION(BlueprintCallable, Category="Bubo Performance")
    void Unbind();

protected:
    virtual void EndPlay(const EEndPlayReason::Type EndPlayReason) override;

private:
    struct FTrack
    {
        FBuboPerformanceFaceRoute Route;
        TArray<double> Times;
        TArray<double> Weights;
        TArray<FQuat> Rotations;
        double NeutralWeight = 0;
    };

    bool HasCurrentBinding() const;

    TArray<FTrack> Tracks;
    TMap<FName, FQuat> FaceRotations;
    TWeakObjectPtr<USkeletalMeshComponent> BoundTarget;
    TWeakObjectPtr<USkeletalMesh> BoundMesh;
    int32 Rate = 0;
    int64 Length = 0;
};

#pragma once

#include "BuboPerformanceFaceComponent.h"
#include "CoreMinimal.h"

class AActor;
class FJsonObject;
class USkeletalMeshComponent;
class UWorld;

struct FCookedFaceActor
{
    AActor* Actor = nullptr;
    USkeletalMeshComponent* Mesh = nullptr;
    UBuboPerformanceFaceComponent* Driver = nullptr;
};

class FCookedFaceProbe
{
public:
    bool Prepare(UWorld* World, const FJsonObject& Basis, const FJsonObject& Receipt,
                 TConstArrayView<uint8> Curves, TFunctionRef<bool(TConstArrayView<uint8>)> VerifyCurves,
                 FJsonObject& Observations, FString& Error);
    bool Present(int32 Sample) const;
    bool Retire(FJsonObject& Observations);
    void Cleanup();

private:
    bool BodyIsStable() const;
    bool VerifyJaw(double Amount, double& ObservedRadians) const;
    bool ReadWeights(USkeletalMeshComponent* Mesh, double Left, double Right,
                     double& ObservedLeft, double& ObservedRight) const;

    FCookedFaceActor First, Other;
    TArray<FBuboPerformanceFaceRoute> Routes;
    FBuboPerformanceFaceRoute Jaw;
    FVector JawAxis = FVector::ZeroVector;
    FName Root, Hand, Prop;
    FTransform HeldRoot, HeldHand, HeldProp;
};

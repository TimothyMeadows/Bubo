#include "BuboPerformanceFaceComponent.h"

#include "Algo/BinarySearch.h"
#include "Components/SkeletalMeshComponent.h"
#include "Containers/StringConv.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "ReferenceSkeleton.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"

namespace
{
bool Failure(FString& Error, const TCHAR* Message)
{
    Error = Message;
    return false;
}

bool ReadInt(const FJsonObject& Object, const TCHAR* Field, int32& Output)
{
    double Value = 0;
    if (!Object.TryGetNumberField(Field, Value) || !FMath::IsFinite(Value) || Value < 0 || Value > MAX_int32)
        return false;
    Output = static_cast<int32>(Value);
    return Output == Value;
}

bool EqualsString(const FJsonObject& Object, const TCHAR* Field, const FString& Expected)
{
    FString Value;
    return Object.TryGetStringField(Field, Value) && Value.Equals(Expected, ESearchCase::CaseSensitive);
}

bool ReadNumbers(const FJsonObject& Object, const TCHAR* Field, int32 Limit, TArray<double>& Output)
{
    const TArray<TSharedPtr<FJsonValue>>* Values = nullptr;
    if (!Object.TryGetArrayField(Field, Values) || !Values || Values->IsEmpty() || Values->Num() > Limit)
        return false;
    Output.Reserve(Values->Num());
    for (const auto& Item : *Values)
    {
        double Value = 0;
        if (!Item || Item->Type != EJson::Number || !Item->TryGetNumber(Value) || !FMath::IsFinite(Value))
            return false;
        Output.Add(Value);
    }
    return true;
}

FQuat ReadQuat(const TArray<double>& Values, int32 Offset)
{
    return FQuat(Values[Offset], Values[Offset + 1], Values[Offset + 2], Values[Offset + 3]);
}

bool IsUnit(const FQuat& Value)
{
    return FMath::Abs(Value.SizeSquared() - 1.0) < 0.002;
}
}

bool UBuboPerformanceFaceComponent::BindCurves(
    TConstArrayView<uint8> Converted, TFunctionRef<bool(TConstArrayView<uint8>)> VerifyConverted,
    const FString& PackageSha256, const FString& RigFingerprint, const FString& Clip,
    USkeletalMeshComponent* Target, USkeletalMesh* ImportedMesh,
    TConstArrayView<FBuboPerformanceFaceRoute> Routes, FString& Error)
{
    Error.Reset();
    if (!IsInGameThread() || !Tracks.IsEmpty() || !IsValid(Target) || Target->GetOwner() != GetOwner() ||
        !IsValid(ImportedMesh) || Target->GetSkeletalMeshAsset() != ImportedMesh || Converted.IsEmpty() ||
        Converted.Num() > 64 * 1024 * 1024 || PackageSha256.Len() != 64 || RigFingerprint.Len() != 64 || Clip.IsEmpty())
        return Failure(Error, TEXT("Invalid presentation assets or changed actor binding."));
    if (!VerifyConverted(Converted))
        return Failure(Error, TEXT("Converted file differs from the host's evidence."));

    FUTF8ToTCHAR Text(reinterpret_cast<const ANSICHAR*>(Converted.GetData()), Converted.Num());
    const FString Json(Text.Length(), Text.Get());
    TSharedPtr<FJsonObject> Packet;
    if (!FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Json), Packet) || !Packet ||
        !EqualsString(*Packet, TEXT("schemaVersion"), TEXT("hephaera-performance-native-curves/v1")) ||
        !EqualsString(*Packet, TEXT("packageSha256"), PackageSha256) ||
        !EqualsString(*Packet, TEXT("rigFingerprint"), RigFingerprint) || !EqualsString(*Packet, TEXT("clip"), Clip))
        return Failure(Error, TEXT("Native performance differs from the reviewed receipt."));

    const TSharedPtr<FJsonObject>* Clock = nullptr;
    const TArray<TSharedPtr<FJsonValue>>* Channels = nullptr;
    int32 NewRate = 0;
    FString LengthText;
    if (!Packet->TryGetObjectField(TEXT("clock"), Clock) || !Clock || !*Clock ||
        !ReadInt(**Clock, TEXT("rate"), NewRate) || NewRate < 1 || NewRate > 1000000000 ||
        !(*Clock)->TryGetStringField(TEXT("length"), LengthText) || LengthText.IsEmpty() || LengthText.Len() > 13 ||
        !Packet->TryGetArrayField(TEXT("channels"), Channels) || !Channels || Channels->IsEmpty() ||
        Channels->Num() > 512 || Channels->Num() != Routes.Num())
        return Failure(Error, TEXT("Invalid master clock or route inventory."));
    const int64 NewLength = FCString::Atoi64(*LengthText);
    if (NewLength < 1 || NewLength > int64(NewRate) * 3600 || LexToString(NewLength) != LengthText)
        return Failure(Error, TEXT("Invalid sample count."));

    TArray<FTrack> Bound;
    TMap<FName, int32> MorphSlots;
    TSet<FName> BoneSlots;
    const auto& Skeleton = ImportedMesh->GetRefSkeleton();
    int32 RemainingKeys = 1200000;
    const double Tolerance = FMath::Max(1.0 / NewRate, 1e-6);
    for (int32 Index = 0; Index < Routes.Num(); ++Index)
    {
        const auto& Route = Routes[Index];
        const auto& Item = (*Channels)[Index];
        if (!Item || Item->Type != EJson::Object || Route.Id.IsEmpty() || Route.ImportedTarget.IsNone())
            return Failure(Error, TEXT("Invalid face route."));
        const TSharedPtr<FJsonObject>& Source = Item->AsObject();
        int32 Node = INDEX_NONE;
        FString Kind;
        auto& Track = Bound.AddDefaulted_GetRef();
        Track.Route = Route;
        if (!Source || !ReadInt(*Source, TEXT("node"), Node) || Node != Route.SourceNode ||
            !EqualsString(*Source, TEXT("id"), Route.Id) || !EqualsString(*Source, TEXT("nodeName"), Route.SourceNodeName) ||
            !EqualsString(*Source, TEXT("name"), Route.SourceTargetName) || !Source->TryGetStringField(TEXT("kind"), Kind) ||
            !ReadNumbers(*Source, TEXT("times"), RemainingKeys, Track.Times) || Track.Times.Num() < 2)
            return Failure(Error, TEXT("Route changed an exported face binding or key count."));
        RemainingKeys -= Track.Times.Num();
        double Previous = -1;
        for (double Time : Track.Times)
        {
            if (Time < 0 || Time <= Previous)
                return Failure(Error, TEXT("Expected strictly ordered finite key times."));
            Previous = Time;
        }
        if (Track.Times[0] > Tolerance || FMath::Abs(Previous - double(NewLength) / NewRate) > Tolerance)
            return Failure(Error, TEXT("Face track does not span the reviewed clip."));

        if (Kind == TEXT("shapeKeyWeight"))
        {
            int32 Primitive, TargetIndex;
            if (!ReadInt(*Source, TEXT("primitive"), Primitive) || Primitive != Route.SourcePrimitive ||
                !ReadInt(*Source, TEXT("targetIndex"), TargetIndex) || TargetIndex != Route.SourceTarget ||
                !ImportedMesh->FindMorphTarget(Route.ImportedTarget) ||
                !Source->TryGetNumberField(TEXT("neutral"), Track.NeutralWeight) ||
                !FMath::IsFinite(float(Track.NeutralWeight)) ||
                !ReadNumbers(*Source, TEXT("weights"), Track.Times.Num(), Track.Weights) ||
                Track.Weights.Num() != Track.Times.Num() || Track.Weights.ContainsByPredicate(
                    [](double Weight) { return !FMath::IsFinite(float(Weight)); }))
                return Failure(Error, TEXT("Invalid morph route or weight range."));
            if (const int32* Existing = MorphSlots.Find(Route.ImportedTarget))
            {
                const FTrack& PreviousTrack = Bound[*Existing];
                if (PreviousTrack.Route.SourceNode != Node || PreviousTrack.Route.Id != Route.Id ||
                    PreviousTrack.Route.SourceTarget != TargetIndex || PreviousTrack.Times != Track.Times ||
                    PreviousTrack.Weights != Track.Weights || PreviousTrack.NeutralWeight != Track.NeutralWeight)
                    return Failure(Error, TEXT("Conflicting routes target one imported morph."));
                Bound.Pop();
                continue;
            }
            MorphSlots.Add(Route.ImportedTarget, Bound.Num() - 1);
        }
        else if (Kind == TEXT("boneRotation"))
        {
            const int32 BoneIndex = Skeleton.FindBoneIndex(Route.ImportedTarget);
            TArray<double> Rest, Rotations;
            if (BoneIndex <= 0 || BoneSlots.Contains(Route.ImportedTarget) || !IsUnit(Route.AxialBasis) ||
                !IsUnit(Route.ImportedBoneRest) ||
                FMath::Abs(Skeleton.GetRefBonePose()[BoneIndex].GetRotation() | Route.ImportedBoneRest) < 0.99999 ||
                !ReadNumbers(*Source, TEXT("neutralQuaternion"), 4, Rest) || Rest.Num() != 4 ||
                !ReadNumbers(*Source, TEXT("rotations"), 4 * Track.Times.Num(), Rotations) ||
                Rotations.Num() != 4 * Track.Times.Num() || !IsUnit(ReadQuat(Rest, 0)))
                return Failure(Error, TEXT("Invalid bone route or changed local rest."));
            BoneSlots.Add(Route.ImportedTarget);
            const FQuat SourceRestInverse = ReadQuat(Rest, 0).GetNormalized().Inverse();
            const FQuat Axis = Route.AxialBasis.GetNormalized();
            for (int32 Key = 0; Key < Track.Times.Num(); ++Key)
            {
                const FQuat Rotation = ReadQuat(Rotations, 4 * Key);
                if (!IsUnit(Rotation))
                    return Failure(Error, TEXT("Invalid curve quaternion."));
                Track.Rotations.Add((Route.ImportedBoneRest * Axis * (SourceRestInverse * Rotation.GetNormalized()) *
                                     Axis.Inverse()).GetNormalized());
            }
        }
        else
            return Failure(Error, TEXT("Unsupported face binding kind."));
    }

    Tracks = MoveTemp(Bound);
    BoundTarget = Target;
    BoundMesh = ImportedMesh;
    Rate = NewRate;
    Length = NewLength;
    return true;
}

bool UBuboPerformanceFaceComponent::HasCurrentBinding() const
{
    return BoundTarget.IsValid() && BoundMesh.IsValid() && BoundTarget->GetSkeletalMeshAsset() == BoundMesh.Get() &&
           BoundTarget->GetOwner() == GetOwner() && !Tracks.IsEmpty();
}

bool UBuboPerformanceFaceComponent::ApplyAtSample(int64 Sample)
{
    if (!IsInGameThread() || !HasCurrentBinding() || Sample < 0 || Sample > Length)
        return false;
    for (const FTrack& Track : Tracks)
    {
        const double Time = FMath::Clamp(double(Sample) / Rate, Track.Times[0], Track.Times.Last());
        const int32 Right = FMath::Min(Algo::LowerBound(Track.Times, Time), Track.Times.Num() - 1);
        const int32 Left = Time == Track.Times[Right] ? Right : Right - 1;
        const double Amount = Left == Right ? 0.0 : (Time - Track.Times[Left]) / (Track.Times[Right] - Track.Times[Left]);
        if (Track.Rotations.IsEmpty())
            BoundTarget->SetMorphTarget(Track.Route.ImportedTarget, float(FMath::Lerp(Track.Weights[Left], Track.Weights[Right], Amount)));
        else
            FaceRotations.Add(Track.Route.ImportedTarget, FQuat::Slerp(Track.Rotations[Left], Track.Rotations[Right], Amount));
    }
    return true;
}

bool UBuboPerformanceFaceComponent::GetFaceBoneRotation(FName Bone, FRotator& LocalRotation) const
{
    LocalRotation = FRotator::ZeroRotator;
    if (!IsInGameThread() || !HasCurrentBinding())
        return false;
    const FQuat* Rotation = FaceRotations.Find(Bone);
    if (!Rotation)
        return false;
    LocalRotation = Rotation->Rotator();
    return true;
}

void UBuboPerformanceFaceComponent::ResetFace()
{
    if (!IsInGameThread())
        return;
    FaceRotations.Reset();
    if (HasCurrentBinding())
        for (const FTrack& Track : Tracks)
            if (Track.Rotations.IsEmpty())
                BoundTarget->SetMorphTarget(Track.Route.ImportedTarget, float(Track.NeutralWeight));
}

void UBuboPerformanceFaceComponent::Unbind()
{
    if (!IsInGameThread())
        return;
    ResetFace();
    Tracks.Reset();
    BoundTarget.Reset();
    BoundMesh.Reset();
}

void UBuboPerformanceFaceComponent::EndPlay(const EEndPlayReason::Type EndPlayReason)
{
    Unbind();
    Super::EndPlay(EndPlayReason);
}

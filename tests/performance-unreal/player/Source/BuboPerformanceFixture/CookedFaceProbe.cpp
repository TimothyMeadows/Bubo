#include "CookedFaceProbe.h"

#include "Animation/AnimSequence.h"
#include "Animation/MorphTarget.h"
#include "Components/SkeletalMeshComponent.h"
#include "Dom/JsonObject.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/SkeletalMeshSocket.h"
#include "Engine/World.h"
#include "GameFramework/Actor.h"
#include "ReferenceSkeleton.h"
#include "Rendering/SkeletalMeshLODRenderData.h"
#include "Rendering/SkeletalMeshRenderData.h"

namespace
{
    bool Fail(FString& Error, const TCHAR* Reason)
    {
        Error = Reason;
        return false;
    }

    FCookedFaceActor SpawnActor(UWorld* World, USkeletalMesh* Imported, double X)
    {
        AActor* Actor = World->SpawnActor<AActor>();
        if (!Actor)
            return {};
        auto* Mesh = NewObject<USkeletalMeshComponent>(Actor);
        Actor->SetRootComponent(Mesh);
        Actor->AddInstanceComponent(Mesh);
        Mesh->SetSkeletalMesh(Imported);
        Mesh->SetCollisionEnabled(ECollisionEnabled::NoCollision);
        Mesh->VisibilityBasedAnimTickOption = EVisibilityBasedAnimTickOption::AlwaysTickPoseAndRefreshBones;
        Mesh->RegisterComponent();
        Actor->SetActorLocation(FVector(X, 0, 0));
        auto* Driver = NewObject<UBuboPerformanceFaceComponent>(Actor);
        Actor->AddInstanceComponent(Driver);
        Driver->RegisterComponent();
        return {Actor, Mesh, Driver};
    }

    FTransform Pose(const USkeletalMeshComponent* Mesh, FName BoneOrSocket)
    {
        return Mesh->GetSocketTransform(BoneOrSocket, RTS_Component);
    }

    TArray<TSharedPtr<FJsonValue>> PropAttachmentPath(const USkeletalMeshComponent* Mesh, FName Prop, FName Hand)
    {
        if (Prop == Hand)
            return {};
        const FReferenceSkeleton& Skeleton = Mesh->GetSkeletalMeshAsset()->GetRefSkeleton();
        TArray<TSharedPtr<FJsonValue>> Path;
        const USkeletalMeshSocket* Socket = Mesh->GetSocketByName(Prop);
        int32 Bone = Skeleton.FindBoneIndex(Socket ? Socket->BoneName : Prop);
        if (Socket)
            Path.Add(MakeShared<FJsonValueString>(Socket->SocketName.ToString()));
        while (Bone > 0 && Path.Num() < 128)
        {
            const FName Name = Skeleton.GetBoneName(Bone);
            Path.Add(MakeShared<FJsonValueString>(Name.ToString()));
            if (Name == Hand)
                return Path;
            const int32 Parent = Skeleton.GetParentIndex(Bone);
            if (Parent >= Bone)
                return {};
            Bone = Parent;
        }
        return {};
    }

    bool ReadQuaternion(const FJsonObject& Object, const TCHAR* Key, FQuat& Value)
    {
        const TArray<TSharedPtr<FJsonValue>>* Components = nullptr;
        if (!Object.TryGetArrayField(Key, Components) || !Components || Components->Num() != 4)
            return false;
        Value = FQuat((*Components)[0]->AsNumber(), (*Components)[1]->AsNumber(),
                      (*Components)[2]->AsNumber(), (*Components)[3]->AsNumber());
        return Value.IsNormalized();
    }

    bool ReadRoute(const FJsonObject& Row, USkeletalMesh* Imported, FBuboPerformanceFaceRoute& Route,
                   int32 SectionsByPrimitive[2], FVector& JawAxis, FString& Error)
    {
        Route.Id = Row.GetStringField(TEXT("id"));
        Route.SourceNode = Row.GetIntegerField(TEXT("node"));
        Route.SourceNodeName = Row.GetStringField(TEXT("nodeName"));
        Route.SourceTargetName = Row.GetStringField(TEXT("name"));
        Route.ImportedTarget = FName(*Row.GetStringField(TEXT("importedTarget")));
        if (Route.Id == TEXT("jaw.open"))
        {
            const TArray<TSharedPtr<FJsonValue>>* Axis = nullptr;
            if (!ReadQuaternion(Row, TEXT("importedBoneRest"), Route.ImportedBoneRest)
                || !ReadQuaternion(Row, TEXT("axialBasis"), Route.AxialBasis)
                || !Row.TryGetArrayField(TEXT("jawAxis"), Axis) || !Axis || Axis->Num() != 3)
                return Fail(Error, TEXT("The reviewed cooked jaw mapping is incomplete."));
            JawAxis = FVector((*Axis)[0]->AsNumber(), (*Axis)[1]->AsNumber(), (*Axis)[2]->AsNumber());
            return JawAxis.IsUnit() || Fail(Error, TEXT("The reviewed jaw measurement axis is invalid."));
        }

        Route.SourcePrimitive = Row.GetIntegerField(TEXT("primitive"));
        Route.SourceTarget = Row.GetIntegerField(TEXT("targetIndex"));
        const bool Left = Route.Id == TEXT("blink.left");
        const int32 Primitive = Route.SourcePrimitive;
        const int32 Section = Row.GetIntegerField(TEXT("section"));
        const FSkeletalMeshRenderData* Render = Imported->GetResourceForRendering();
        const UMorphTarget* Morph = Imported->FindMorphTarget(Route.ImportedTarget);
        if ((!Left && Route.Id != TEXT("blink.right")) || Primitive < 0 || Primitive > 1
            || !Render || Render->LODRenderData.IsEmpty() || !Morph || !Morph->HasDataForLOD(0)
            || !Render->LODRenderData[0].RenderSections.IsValidIndex(Section)
            || Render->LODRenderData[0].RenderSections[Section].NumVertices == 0
            || (!(Left && Primitive == 0) && !Morph->HasDataForSection(0, Section)))
            return Fail(Error, TEXT("The cooked skeletal mesh lost a reviewed morph section or target."));
        if (SectionsByPrimitive[Primitive] != INDEX_NONE && SectionsByPrimitive[Primitive] != Section)
            return Fail(Error, TEXT("Cooked routes disagree about the section for one source primitive."));
        SectionsByPrimitive[Primitive] = Section;
        return true;
    }

    bool IsMotion(double Motion)
    {
        return FMath::IsFinite(Motion) && Motion > 0.01 && Motion < 5000.0;
    }
}

bool FCookedFaceProbe::Prepare(UWorld* World, const FJsonObject& Basis, const FJsonObject& Receipt,
                               TConstArrayView<uint8> Curves, TFunctionRef<bool(TConstArrayView<uint8>)> VerifyCurves,
                               FJsonObject& Observations, FString& Error)
{
    auto* Imported = LoadObject<USkeletalMesh>(nullptr, *Basis.GetStringField(TEXT("mesh")));
    auto* Idle = LoadObject<UAnimSequence>(nullptr, *Basis.GetStringField(TEXT("body")));
    if (!Imported || !Idle || Idle->GetFName() != FName(TEXT("ForgeIdle")) || !Idle->GetSkeleton()
        || Imported->GetSkeleton() != Idle->GetSkeleton() || Idle->GetPlayLength() <= 0)
        return Fail(Error, TEXT("The packaged project lacks the reviewed cooked skeletal mesh and ForgeIdle."));

    const TArray<TSharedPtr<FJsonValue>>* Rows = nullptr;
    if (!Receipt.TryGetArrayField(TEXT("routes"), Rows) || !Rows || Rows->Num() != 5)
        return Fail(Error, TEXT("The packaged fixture needs the five exact reviewed facial routes."));
    int32 SectionsByPrimitive[2] = {INDEX_NONE, INDEX_NONE};
    for (const auto& Value : *Rows)
    {
        if (!Value.IsValid() || Value->Type != EJson::Object)
            return Fail(Error, TEXT("The cooked fixture contains a malformed route."));
        FBuboPerformanceFaceRoute Route;
        if (!ReadRoute(*Value->AsObject(), Imported, Route, SectionsByPrimitive, JawAxis, Error))
            return false;
        if (Route.Id == TEXT("jaw.open"))
            Jaw = Route;
        Routes.Add(Route);
    }
    Root = FName(*Basis.GetStringField(TEXT("root")));
    Hand = FName(*Basis.GetStringField(TEXT("hand")));
    Prop = FName(*Basis.GetStringField(TEXT("prop")));
    if (SectionsByPrimitive[0] == INDEX_NONE || SectionsByPrimitive[1] == INDEX_NONE
        || SectionsByPrimitive[0] == SectionsByPrimitive[1] || Jaw.Id != TEXT("jaw.open")
        || Imported->GetRefSkeleton().FindBoneIndex(Root) != 0 || Imported->GetRefSkeleton().FindBoneIndex(Hand) <= 0)
        return Fail(Error, TEXT("The cooked fixture lost split ownership, root, hand or jaw bindings."));

    First = SpawnActor(World, Imported, -100);
    Other = SpawnActor(World, Imported, 100);
    if (!First.Driver || !Other.Driver || First.Actor == Other.Actor)
        return Fail(Error, TEXT("Unable to spawn two independent instances of the cooked actor."));
    const auto Attachment = PropAttachmentPath(First.Mesh, Prop, Hand);
    if (Attachment.IsEmpty() || First.Mesh->GetSocketByName(Root) || First.Mesh->GetSocketByName(Hand))
        return Fail(Error, TEXT("The cooked prop attachment is not below the reviewed hand."));

    const FString Package = Basis.GetStringField(TEXT("packageSha256"));
    const FString Rig = Basis.GetStringField(TEXT("rigFingerprint"));
    const FString Clip = Basis.GetStringField(TEXT("clip"));
    if (First.Driver->BindCurves(Curves, VerifyCurves, Package, Rig, Clip, Other.Mesh, Imported, Routes, Error)
        || !First.Driver->BindCurves(Curves, VerifyCurves, Package, Rig, Clip, First.Mesh, Imported, Routes, Error)
        || !Other.Driver->BindCurves(Curves, VerifyCurves, Package, Rig, Clip, Other.Mesh, Imported, Routes, Error))
        return Fail(Error, TEXT("The cooked actor receiver could not independently bind the reviewed curves."));

    First.Mesh->PlayAnimation(Idle, false);
    First.Mesh->SetPosition(0, false);
    First.Mesh->TickAnimation(0, false);
    First.Mesh->RefreshBoneTransforms(nullptr);
    const FTransform HandStart = Pose(First.Mesh, Hand);
    const FTransform PropStart = Pose(First.Mesh, Prop);
    First.Mesh->SetPosition(Idle->GetPlayLength() * 0.5f, false);
    First.Mesh->TickAnimation(0, false);
    First.Mesh->RefreshBoneTransforms(nullptr);
    First.Mesh->SetPlayRate(0);
    HeldHand = Pose(First.Mesh, Hand);
    HeldProp = Pose(First.Mesh, Prop);
    HeldRoot = Pose(First.Mesh, Root);
    const double HandMotion = FVector::Distance(HandStart.GetLocation(), HeldHand.GetLocation());
    const double PropMotion = FVector::Distance(PropStart.GetLocation(), HeldProp.GetLocation());
    if (!IsMotion(HandMotion) || !IsMotion(PropMotion))
        return Fail(Error, TEXT("Sampling cooked ForgeIdle did not move both the hand and its prop."));

    double LeftPeak = 0, RightPeak = 0, OtherLeft = 0, OtherRight = 0, LeftMid = 0, RightMid = 0;
    double JawAngle = 0;
    if (!First.Driver->ApplyAtSample(24000) || !Other.Driver->ApplyAtSample(0)
        || !ReadWeights(First.Mesh, 0.825, 0.16, LeftPeak, RightPeak)
        || !ReadWeights(Other.Mesh, 0.075, 0, OtherLeft, OtherRight) || !VerifyJaw(1.0, JawAngle))
        return Fail(Error, TEXT("The cooked receiver lost the authored peak, jaw or actor isolation."));

    if (!First.Driver->ApplyAtSample(12000) || !ReadWeights(First.Mesh, 0.45, 0.08, LeftMid, RightMid)
        || First.Driver->ApplyAtSample(-1) || First.Driver->ApplyAtSample(48001) || !BodyIsStable()
        || !Present(0))
        return Fail(Error, TEXT("Cooked interpolation, signed jaw, sample limits or body ownership failed."));

    for (const TCHAR* Key : {TEXT("cookedActor"), TEXT("morphSections"), TEXT("twoActors"), TEXT("bodyPreserved")})
        Observations.SetBoolField(Key, true);
    Observations.SetNumberField(TEXT("leftPeak"), LeftPeak);
    Observations.SetNumberField(TEXT("rightPeak"), RightPeak);
    Observations.SetNumberField(TEXT("otherLeft"), OtherLeft);
    Observations.SetNumberField(TEXT("otherRight"), OtherRight);
    Observations.SetNumberField(TEXT("leftMid"), LeftMid);
    Observations.SetNumberField(TEXT("rightMid"), RightMid);
    Observations.SetNumberField(TEXT("jawRadians"), JawAngle);
    Observations.SetNumberField(TEXT("handMotionCm"), HandMotion);
    Observations.SetNumberField(TEXT("propMotionCm"), PropMotion);
    Observations.SetArrayField(TEXT("propAttachmentPath"), Attachment);
    return true;
}

bool FCookedFaceProbe::BodyIsStable() const
{
    return HeldRoot.Equals(Pose(First.Mesh, Root), 0.001) && HeldHand.Equals(Pose(First.Mesh, Hand), 0.001)
        && HeldProp.Equals(Pose(First.Mesh, Prop), 0.001);
}

bool FCookedFaceProbe::VerifyJaw(double Amount, double& ObservedRadians) const
{
    FRotator Rotation;
    if (!First.Driver->GetFaceBoneRotation(Jaw.ImportedTarget, Rotation))
        return false;
    const FQuat Relative = Jaw.ImportedBoneRest.Inverse() * Rotation.Quaternion();
    const FVector Vector(Relative.X, Relative.Y, Relative.Z);
    const double Projection = FVector::DotProduct(Vector, JawAxis);
    ObservedRadians = 2 * FMath::Atan2(Relative.W < 0 ? -Projection : Projection, FMath::Abs(Relative.W));
    return FMath::IsNearlyEqual(ObservedRadians, 0.3 * Amount, 0.001)
        && (Vector - JawAxis * Projection).IsNearlyZero(0.001);
}

bool FCookedFaceProbe::ReadWeights(USkeletalMeshComponent* Mesh, double Left, double Right,
                                  double& ObservedLeft, double& ObservedRight) const
{
    for (const auto& Route : Routes)
    {
        if (Route.SourcePrimitive == INDEX_NONE)
            continue;
        const bool IsLeft = Route.Id == TEXT("blink.left");
        double& Observed = IsLeft ? ObservedLeft : ObservedRight;
        Observed = Mesh->GetMorphTarget(Route.ImportedTarget);
        if (!FMath::IsNearlyEqual(Observed, IsLeft ? Left : Right, 0.0002))
            return false;
    }
    return true;
}

bool FCookedFaceProbe::Present(int32 Sample) const
{
    const double Amount = 1.0 - FMath::Abs(double(Sample) - 24000.0) / 24000.0;
    double Left = 0, Right = 0, OtherLeft = 0, OtherRight = 0, JawAngle = 0;
    return First.Driver->ApplyAtSample(Sample) && VerifyJaw(Amount, JawAngle)
        && ReadWeights(First.Mesh, 0.075 + 0.75 * Amount, 0.16 * Amount, Left, Right)
        && ReadWeights(Other.Mesh, 0.075, 0, OtherLeft, OtherRight) && BodyIsStable();
}

bool FCookedFaceProbe::Retire(FJsonObject& Observations)
{
    First.Driver->Unbind();
    First.Driver->Unbind();
    double Left = 0, Right = 0, OtherLeft = 0, OtherRight = 0;
    FRotator Rotation;
    if (!ReadWeights(First.Mesh, 0.075, 0, Left, Right) || First.Driver->ApplyAtSample(0)
        || First.Driver->GetFaceBoneRotation(Jaw.ImportedTarget, Rotation) || !BodyIsStable()
        || !Other.Driver->ApplyAtSample(24000) || !ReadWeights(Other.Mesh, 0.825, 0.16, OtherLeft, OtherRight))
        return false;
    Other.Driver->Unbind();
    Observations.SetBoolField(TEXT("bodyPreservedAfterUnbind"), true);
    Observations.SetBoolField(TEXT("unbound"), true);
    Observations.SetNumberField(TEXT("leftReset"), Left);
    Observations.SetNumberField(TEXT("rightReset"), Right);
    Cleanup();
    return true;
}

void FCookedFaceProbe::Cleanup()
{
    for (FCookedFaceActor* Owner : {&First, &Other})
    {
        if (IsValid(Owner->Driver))
            Owner->Driver->Unbind();
        if (IsValid(Owner->Actor))
            Owner->Actor->Destroy();
        *Owner = {};
    }
}

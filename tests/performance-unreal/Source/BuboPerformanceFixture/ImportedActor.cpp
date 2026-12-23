#include "Modules/ModuleManager.h"

IMPLEMENT_PRIMARY_GAME_MODULE(FDefaultGameModuleImpl, BuboPerformanceFixture, "BuboPerformanceFixture");

#if WITH_EDITOR && WITH_DEV_AUTOMATION_TESTS

#include "Animation/AnimSequence.h"
#include "Animation/MorphTarget.h"
#include "BuboPerformanceFaceComponent.h"
#include "Components/SkeletalMeshComponent.h"
#include "Dom/JsonObject.h"
#include "EditorFramework/AssetImportData.h"
#include "Engine/SkeletalMesh.h"
#include "Engine/SkeletalMeshSocket.h"
#include "Engine/World.h"
#include "GameFramework/Actor.h"
#include "HAL/FileManager.h"
#include "Misc/AutomationTest.h"
#include "Misc/CommandLine.h"
#include "Misc/EngineVersion.h"
#include "Misc/FileHelper.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Misc/SecureHash.h"
#include "Misc/ScopeExit.h"
#include "Rendering/SkeletalMeshRenderData.h"
#include "Serialization/JsonSerializer.h"
#include "Sound/SoundWave.h"

THIRD_PARTY_INCLUDES_START
#include <openssl/sha.h>
THIRD_PARTY_INCLUDES_END

namespace
{
    using FFixtureObject = TSharedPtr<FJsonObject>;

    constexpr int32 DocumentLimit = 65536;
    constexpr int32 CurvesLimit = 8 * 1024 * 1024;
    constexpr int32 GlbLimit = 64 * 1024 * 1024;

    bool ReadBytes(const FString& Path, int32 Limit, TArray<uint8>& Bytes)
    {
        const int64 Size = IFileManager::Get().FileSize(*Path);
        return Size > 0 && Size <= Limit && FFileHelper::LoadFileToArray(Bytes, *Path)
            && Bytes.Num() == Size;
    }

    FFixtureObject ReadObject(TConstArrayView<uint8> Bytes)
    {
        const FUTF8ToTCHAR Decoded(reinterpret_cast<const ANSICHAR*>(Bytes.GetData()), Bytes.Num());
        const FString Text(Decoded.Length(), Decoded.Get());
        FFixtureObject Value;
        return FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Text), Value) ? Value : nullptr;
    }

    FString Digest(TConstArrayView<uint8> Bytes)
    {
        uint8 Buffer[SHA256_DIGEST_LENGTH];
        return SHA256(Bytes.GetData(), Bytes.Num(), Buffer) ? BytesToHex(Buffer, UE_ARRAY_COUNT(Buffer)).ToLower()
                                                           : FString();
    }

    bool IsLowerHex(const FString& Value, int32 Width)
    {
        if (Value.Len() != Width)
            return false;
        for (const TCHAR C : Value)
            if (!((C >= '0' && C <= '9') || (C >= 'a' && C <= 'f')))
                return false;
        return true;
    }

    bool ImportMatches(const UAssetImportData* Data, TConstArrayView<uint8> Source, const TCHAR* Filename)
    {
        if (!Data)
            return false;
        FMD5 Hash;
        Hash.Update(Source.GetData(), Source.Num());
        FMD5Hash Import;
        Import.Set(Hash);
        const auto& Files = Data->GetSourceData().SourceFiles;
        return Files.Num() == 1 && Files[0].FileHash == Import
            && FPaths::GetCleanFilename(Files[0].RelativeFilename).Equals(Filename, ESearchCase::CaseSensitive);
    }

    bool VerifyImportedTone(const FString& Input, const FJsonObject& Audio)
    {
        constexpr int32 Rate = 24000;
        constexpr int32 Frames = 50500;
        // The guarded runner writes a fixed PCM16 RIFF header and authenticates every byte.
        constexpr int32 HeaderSize = 44;
        constexpr int32 PcmSize = Frames * sizeof(int16);
        constexpr const TCHAR* Filename = TEXT("BuboFixtureTone.wav");
        constexpr const TCHAR* ObjectPath = TEXT("/Game/BuboFixtureTone.BuboFixtureTone");
        const FString WavPath = FPaths::Combine(Input, Filename);
        TArray<uint8> Wav;
        if (Audio.GetStringField(TEXT("object")) != ObjectPath || Audio.GetIntegerField(TEXT("rate")) != Rate ||
            Audio.GetIntegerField(TEXT("frames")) != Frames || Audio.GetIntegerField(TEXT("playableStart")) != 1200 ||
            Audio.GetIntegerField(TEXT("playableEnd")) != 49200 ||
            !ReadBytes(WavPath, HeaderSize + PcmSize, Wav) || Wav.Num() != HeaderSize + PcmSize ||
            Digest(Wav) != Audio.GetStringField(TEXT("sha256")))
            return false;

        const auto* Wave = LoadObject<USoundWave>(nullptr, ObjectPath);
        TArray<uint8> Imported;
        uint32 SampleRate = 0;
        uint16 Channels = 0;
        return Wave && ImportMatches(Wave->AssetImportData, Wav, Filename) &&
            Wave->GetImportedSoundWaveData(Imported, SampleRate, Channels) && SampleRate == Rate && Channels == 1 &&
            Imported.Num() == PcmSize && FMemory::Memcmp(Imported.GetData(), Wav.GetData() + HeaderSize, PcmSize) == 0;
    }

    FQuat ReadQuaternion(const FJsonObject& Object, const TCHAR* Key)
    {
        const TArray<TSharedPtr<FJsonValue>>& Values = Object.GetArrayField(Key);
        check(Values.Num() == 4);
        return FQuat(Values[0]->AsNumber(), Values[1]->AsNumber(), Values[2]->AsNumber(), Values[3]->AsNumber());
    }

    bool SectionHasExpectedDeformation(USkeletalMesh* Mesh, FName Target, int32 Section, bool ShouldDeform)
    {
        const FSkeletalMeshRenderData* Render = Mesh->GetResourceForRendering();
        const UMorphTarget* Morph = Mesh->FindMorphTarget(Target);
        if (!Render || Render->LODRenderData.IsEmpty() || !Morph)
            return false;
        const auto& Sections = Render->LODRenderData[0].RenderSections;
        if (!Sections.IsValidIndex(Section))
            return false;
        const uint32 First = Sections[Section].BaseVertexIndex;
        const uint32 Count = Sections[Section].NumVertices;
        int32 DeltaCount = 0;
        const FMorphTargetDelta* Deltas = Morph->GetMorphTargetDelta(0, DeltaCount);
        if (Count == 0 || !Deltas || DeltaCount <= 0)
            return false;
        bool Deforms = false;
        for (int32 Index = 0; Index < DeltaCount; ++Index)
        {
            const auto& Delta = Deltas[Index];
            if (Delta.SourceIdx >= First && Delta.SourceIdx - First < Count)
            {
                if (Delta.PositionDelta.ContainsNaN())
                    return false;
                Deforms |= !Delta.PositionDelta.IsNearlyZero();
            }
        }
        return Deforms == ShouldDeform && (!Deforms || Morph->HasDataForSection(0, Section));
    }

    struct FFixtureActor
    {
        AActor* Actor = nullptr;
        USkeletalMeshComponent* Mesh = nullptr;
        UBuboPerformanceFaceComponent* Driver = nullptr;
    };

    FFixtureActor SpawnFixtureActor(UWorld* World, USkeletalMesh* Imported)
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
        auto* Driver = NewObject<UBuboPerformanceFaceComponent>(Actor);
        Actor->AddInstanceComponent(Driver);
        Driver->RegisterComponent();
        return {Actor, Mesh, Driver};
    }

    FTransform Pose(USkeletalMeshComponent* Mesh, FName BoneOrSocket)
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

    bool ReadWeights(USkeletalMeshComponent* Mesh, TConstArrayView<FBuboPerformanceFaceRoute> Routes,
                     double Left, double Right, double& ObservedLeft, double& ObservedRight)
    {
        for (const FBuboPerformanceFaceRoute& Route : Routes)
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
}

IMPLEMENT_SIMPLE_AUTOMATION_TEST(FBuboImportedPerformanceTest, "Bubo.Performance.ImportedActor",
    EAutomationTestFlags::EditorContext | EAutomationTestFlags::EngineFilter)

bool FBuboImportedPerformanceTest::RunTest(const FString& Parameters)
{
    FString Nonce, BasisDigest, EditorDigest, UbtDigest;
    const TCHAR* CommandLine = FCommandLine::Get();
    if (!FParse::Value(CommandLine, TEXT("BuboNonce="), Nonce) || !IsLowerHex(Nonce, 32) ||
        !FParse::Value(CommandLine, TEXT("BuboBasisSha256="), BasisDigest) || !IsLowerHex(BasisDigest, 64) ||
        !FParse::Value(CommandLine, TEXT("BuboEditorSha256="), EditorDigest) || !IsLowerHex(EditorDigest, 64) ||
        !FParse::Value(CommandLine, TEXT("BuboUbtSha256="), UbtDigest) || !IsLowerHex(UbtDigest, 64))
    {
        AddError(TEXT("Launch the fixture from the guarded Unreal runner."));
        return false;
    }

    const FString Input = FPaths::Combine(FPaths::ProjectDir(), TEXT("BuboPerformanceInput"));
    const FString GlbPath = FPaths::Combine(Input, TEXT("performance.glb"));
    TArray<uint8> BasisBytes, RouteBytes, Curves, Glb;
    if (!ReadBytes(FPaths::Combine(Input, TEXT("basis.json")), DocumentLimit, BasisBytes) ||
        Digest(BasisBytes) != BasisDigest)
    {
        AddError(TEXT("The staged fixture basis differs from the guarded launch."));
        return false;
    }
    const FFixtureObject Basis = ReadObject(BasisBytes);
    if (!Basis || !ReadBytes(FPaths::Combine(Input, TEXT("routes.json")), DocumentLimit, RouteBytes) ||
        Digest(RouteBytes) != Basis->GetStringField(TEXT("routesSha256")) ||
        !ReadBytes(FPaths::Combine(Input, TEXT("curves.json")), CurvesLimit, Curves) ||
        Digest(Curves) != Basis->GetStringField(TEXT("curvesSha256")) ||
        !ReadBytes(GlbPath, GlbLimit, Glb) || Digest(Glb) != Basis->GetStringField(TEXT("glbSha256")))
    {
        AddError(TEXT("The fixture routes, converted curves or GLB changed."));
        return false;
    }
    const FFixtureObject Receipt = ReadObject(RouteBytes);
    const FEngineVersion& Engine = FEngineVersion::Current();
    const FString Version = FString::Printf(TEXT("%u.%u.%u"), Engine.GetMajor(), Engine.GetMinor(), Engine.GetPatch());
    if (!Receipt || Version != Basis->GetStringField(TEXT("engineVersion")))
    {
        AddError(TEXT("The launched Editor differs from the reviewed engine patch."));
        return false;
    }

    auto* Imported = LoadObject<USkeletalMesh>(nullptr, *Basis->GetStringField(TEXT("mesh")));
    auto* Idle = LoadObject<UAnimSequence>(nullptr, *Basis->GetStringField(TEXT("body")));
    if (!Imported || !Idle || Idle->GetFName() != FName(TEXT("ForgeIdle")) || !Idle->GetSkeleton() || Imported->GetSkeleton() != Idle->GetSkeleton() ||
        !ImportMatches(Imported->GetAssetImportData(), Glb, TEXT("performance.glb")) ||
        !ImportMatches(Idle->AssetImportData, Glb, TEXT("performance.glb")) || Idle->GetPlayLength() <= 0)
    {
        AddError(TEXT("The reviewed mesh and body animation must load and retain import metadata for the exact GLB."));
        return false;
    }
    const bool HasAudio = Basis->HasField(TEXT("audio"));
    const TSharedPtr<FJsonObject>* Audio = nullptr;
    if (HasAudio && (!Basis->TryGetObjectField(TEXT("audio"), Audio) || !Audio || !Audio->IsValid() ||
        !VerifyImportedTone(Input, **Audio)))
    {
        AddError(TEXT("The imported diagnostic SoundWave must retain the bound WAV source and exact mono PCM."));
        return false;
    }

    TArray<FBuboPerformanceFaceRoute> Routes;
    FBuboPerformanceFaceRoute Jaw;
    FVector JawAxis = FVector::ZeroVector;
    for (const TSharedPtr<FJsonValue>& RouteValue : Receipt->GetArrayField(TEXT("routes")))
    {
        const auto RouteObject = RouteValue->AsObject();
        FBuboPerformanceFaceRoute Route;
        Route.Id = RouteObject->GetStringField(TEXT("id"));
        Route.SourceNode = RouteObject->GetIntegerField(TEXT("node"));
        Route.SourceNodeName = RouteObject->GetStringField(TEXT("nodeName"));
        Route.SourceTargetName = RouteObject->GetStringField(TEXT("name"));
        Route.ImportedTarget = FName(*RouteObject->GetStringField(TEXT("importedTarget")));
        if (RouteObject->HasField(TEXT("primitive")))
        {
            Route.SourcePrimitive = RouteObject->GetIntegerField(TEXT("primitive"));
            Route.SourceTarget = RouteObject->GetIntegerField(TEXT("targetIndex"));
            // The fixture's left lid is intentionally neutral on its first primitive.
            const bool ShouldDeform = Route.Id != TEXT("blink.left") || Route.SourcePrimitive != 0;
            if (!SectionHasExpectedDeformation(Imported, Route.ImportedTarget,
                                              RouteObject->GetIntegerField(TEXT("section")), ShouldDeform))
            {
                AddError(TEXT("An imported facial route lost its reviewed section deformation or neutral delta."));
                return false;
            }
        }
        else
        {
            Route.ImportedBoneRest = ReadQuaternion(*RouteObject, TEXT("importedBoneRest"));
            Route.AxialBasis = ReadQuaternion(*RouteObject, TEXT("axialBasis"));
            const auto& Components = RouteObject->GetArrayField(TEXT("jawAxis"));
            if (Components.Num() != 3)
            {
                AddError(TEXT("The fixture needs an independently calibrated jaw measurement axis."));
                return false;
            }
            JawAxis = FVector(Components[0]->AsNumber(), Components[1]->AsNumber(), Components[2]->AsNumber());
            Jaw = Route;
        }
        Routes.Add(Route);
    }
    const FName Root(*Receipt->GetStringField(TEXT("root")));
    const FName Hand(*Receipt->GetStringField(TEXT("hand")));
    const FName Prop(*Receipt->GetStringField(TEXT("prop")));
    if (Imported->GetRefSkeleton().FindBoneIndex(Root) != 0 || Imported->GetRefSkeleton().FindBoneIndex(Hand) <= 0 ||
        Routes.Num() != 5 || Jaw.Id != TEXT("jaw.open") || !JawAxis.IsUnit())
    {
        AddError(TEXT("The imported actor lacks a reviewed root, hand, jaw or split morph route."));
        return false;
    }

    UWorld* World = UWorld::CreateWorld(EWorldType::Game, false);
    if (!World)
    {
        AddError(TEXT("Could not create a disposable Unreal fixture world."));
        return false;
    }
    ON_SCOPE_EXIT { World->DestroyWorld(false); };
    const FFixtureActor First = SpawnFixtureActor(World, Imported);
    const FFixtureActor Other = SpawnFixtureActor(World, Imported);
    if (!First.Driver || !Other.Driver || First.Actor == Other.Actor)
    {
        AddError(TEXT("An independent actor instance is absent."));
        return false;
    }
    const auto Attachment = PropAttachmentPath(First.Mesh, Prop, Hand);
    if (Attachment.IsEmpty() || First.Mesh->GetSocketByName(Root) || First.Mesh->GetSocketByName(Hand))
    {
        AddError(TEXT("The imported prop must attach below the reviewed hand, with unambiguous root and hand bones."));
        return false;
    }

    const FString Package = Basis->GetStringField(TEXT("packageSha256"));
    const FString Rig = Basis->GetStringField(TEXT("rigFingerprint"));
    const FString Clip = Basis->GetStringField(TEXT("clip"));
    const FString CurvesDigest = Basis->GetStringField(TEXT("curvesSha256"));
    auto VerifyCurves = [&CurvesDigest](TConstArrayView<uint8> Bytes) { return Digest(Bytes) == CurvesDigest; };
    FString Error;
    if (First.Driver->BindCurves(Curves, VerifyCurves, Package, Rig, Clip, Other.Mesh, Imported, Routes, Error) ||
        !First.Driver->BindCurves(Curves, VerifyCurves, Package, Rig, Clip, First.Mesh, Imported, Routes, Error) ||
        !Other.Driver->BindCurves(Curves, VerifyCurves, Package, Rig, Clip, Other.Mesh, Imported, Routes, Error))
    {
        AddError(TEXT("Exact converted curves must bind only to the verified instance. ") + Error);
        return false;
    }

    First.Mesh->PlayAnimation(Idle, false);
    First.Mesh->SetPosition(0, false);
    First.Mesh->TickAnimation(0, false);
    First.Mesh->RefreshBoneTransforms(nullptr);
    const FTransform HandStart = Pose(First.Mesh, Hand);
    const FTransform PropStart = Pose(First.Mesh, Prop);
    First.Mesh->SetPosition(Idle->GetPlayLength() * 0.5f, false);
    First.Mesh->TickAnimation(0, false);
    First.Mesh->RefreshBoneTransforms(nullptr);
    const FTransform HeldHand = Pose(First.Mesh, Hand);
    const FTransform HeldRoot = Pose(First.Mesh, Root);
    const FTransform HeldProp = Pose(First.Mesh, Prop);
    const double HandMotion = FVector::Distance(HandStart.GetLocation(), HeldHand.GetLocation());
    const double PropMotion = FVector::Distance(PropStart.GetLocation(), HeldProp.GetLocation());
    if (!FMath::IsFinite(HandMotion) || HandMotion <= 0.01 || HandMotion >= 5000 ||
        !FMath::IsFinite(PropMotion) || PropMotion <= 0.01 || PropMotion >= 5000)
    {
        AddError(TEXT("The glTF body animation did not move the protected hand and its prop."));
        return false;
    }
    auto HeldBodyIsStable = [&]()
    {
        return HeldRoot.Equals(Pose(First.Mesh, Root), 0.001) && HeldHand.Equals(Pose(First.Mesh, Hand), 0.001)
            && HeldProp.Equals(Pose(First.Mesh, Prop), 0.001);
    };

    double LeftPeak = 0, RightPeak = 0, OtherLeft = 0, OtherRight = 0, LeftMid = 0, RightMid = 0;
    FRotator Rotation;
    if (!First.Driver->ApplyAtSample(24000) || !Other.Driver->ApplyAtSample(0) ||
        !ReadWeights(First.Mesh, Routes, 0.825, 0.16, LeftPeak, RightPeak) ||
        !ReadWeights(Other.Mesh, Routes, 0.075, 0, OtherLeft, OtherRight) ||
        !First.Driver->GetFaceBoneRotation(Jaw.ImportedTarget, Rotation))
    {
        AddError(TEXT("The real Unreal receiver lost facial pose, asymmetry or per-actor isolation."));
        return false;
    }
    const FQuat Relative = Jaw.ImportedBoneRest.Inverse() * Rotation.Quaternion();
    const FVector Vector(Relative.X, Relative.Y, Relative.Z);
    const double Projection = FVector::DotProduct(Vector, JawAxis);
    const double JawAngle = 2 * FMath::Atan2(Relative.W < 0 ? -Projection : Projection, FMath::Abs(Relative.W));
    if (!FMath::IsNearlyEqual(JawAngle, 0.3, 0.001) || !(Vector - JawAxis * Projection).IsNearlyZero(0.001) ||
        !First.Driver->ApplyAtSample(12000) || !ReadWeights(First.Mesh, Routes, 0.45, 0.08, LeftMid, RightMid) ||
        First.Driver->ApplyAtSample(-1) || First.Driver->ApplyAtSample(48001) ||
        !HeldBodyIsStable())
    {
        AddError(TEXT("The signed jaw, sampled weights or protected body transforms changed unexpectedly."));
        return false;
    }

    First.Driver->Unbind();
    First.Driver->Unbind();
    double LeftReset = 0, RightReset = 0;
    if (!ReadWeights(First.Mesh, Routes, 0.075, 0, LeftReset, RightReset) ||
        First.Driver->ApplyAtSample(0) || First.Driver->GetFaceBoneRotation(Jaw.ImportedTarget, Rotation) ||
        !Other.Driver->ApplyAtSample(24000) || !HeldBodyIsStable())
    {
        AddError(TEXT("Actor teardown changed the protected body, neutral pose or independent playback."));
        return false;
    }
    Other.Driver->Unbind();

    const auto Observations = MakeShared<FJsonObject>();
    for (const TCHAR* Key : {TEXT("sourceImportVerified"), TEXT("twoActors"), TEXT("sectionDeltas"),
                            TEXT("bodyPreserved"), TEXT("unbound"), TEXT("bodyPreservedAfterUnbind")})
        Observations->SetBoolField(Key, true);
    Observations->SetNumberField(TEXT("leftPeak"), LeftPeak);
    Observations->SetNumberField(TEXT("rightPeak"), RightPeak);
    Observations->SetNumberField(TEXT("otherLeft"), OtherLeft);
    Observations->SetNumberField(TEXT("otherRight"), OtherRight);
    Observations->SetNumberField(TEXT("leftMid"), LeftMid);
    Observations->SetNumberField(TEXT("rightMid"), RightMid);
    Observations->SetNumberField(TEXT("leftReset"), LeftReset);
    Observations->SetNumberField(TEXT("rightReset"), RightReset);
    Observations->SetNumberField(TEXT("jawRadians"), JawAngle);
    Observations->SetNumberField(TEXT("handMotionCm"), HandMotion);
    Observations->SetNumberField(TEXT("propMotionCm"), PropMotion);
    Observations->SetArrayField(TEXT("propAttachmentPath"), Attachment);
    if (HasAudio)
        Observations->SetBoolField(TEXT("audioImportVerified"), true);
    Basis->SetStringField(TEXT("editorSha256"), EditorDigest);
    Basis->SetStringField(TEXT("ubtSha256"), UbtDigest);
    const auto Report = MakeShared<FJsonObject>();
    Report->SetStringField(TEXT("schemaVersion"), TEXT("bubo-unreal-editor-qualification/v1"));
    Report->SetStringField(TEXT("nonce"), Nonce);
    Report->SetObjectField(TEXT("basis"), Basis);
    Report->SetObjectField(TEXT("observations"), Observations);
    FString Json;
    const auto Writer = TJsonWriterFactory<>::Create(&Json);
    const FString Path = FPaths::Combine(FPaths::ProjectSavedDir(), TEXT("BuboPerformanceObservation.json"));
    if (!FJsonSerializer::Serialize(Report, Writer) ||
        IFileManager::Get().FileExists(*Path) ||
        !FFileHelper::SaveStringToFile(Json, *Path, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM))
    {
        AddError(TEXT("Could not create a fresh Unreal observation."));
        return false;
    }
    return true;
}
#endif

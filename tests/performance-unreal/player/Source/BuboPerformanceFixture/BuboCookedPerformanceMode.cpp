#include "BuboCookedPerformanceMode.h"

#include "Async/Async.h"
#include "Components/AudioComponent.h"
#include "Dom/JsonObject.h"
#include "HAL/FileManager.h"
#include "HAL/PlatformMisc.h"
#include "HAL/PlatformProcess.h"
#include "HAL/PlatformProperties.h"
#include "HAL/PlatformTime.h"
#include "Misc/CommandLine.h"
#include "Misc/EngineVersion.h"
#include "Misc/FileHelper.h"
#include "Misc/Parse.h"
#include "Misc/Paths.h"
#include "Misc/ScopeExit.h"
#include "Serialization/Archive.h"
#include "Serialization/JsonSerializer.h"
#include "Sound/SoundWave.h"

#if PLATFORM_WINDOWS
THIRD_PARTY_INCLUDES_START
#include <openssl/evp.h>
THIRD_PARTY_INCLUDES_END
#endif

namespace
{
    constexpr int32 Rate = 24000;
    constexpr int32 SoundFrames = 50500;
    constexpr int32 PlayableStart = 1200;
    constexpr int32 PlayableEnd = 49200;
    constexpr int32 SeekStart = 25200;
    constexpr int32 MaxCallbackSamples = 4800;
    constexpr double SeekDeadlineSeconds = 0.75;
    constexpr int32 DocumentLimit = 65536;
    constexpr int32 CurvesLimit = 8 * 1024 * 1024;
    constexpr TCHAR SoundObject[] = TEXT("/Game/BuboFixtureTone.BuboFixtureTone");

    bool IsLowerHex(const FString& Value, int32 Width)
    {
        if (Value.Len() != Width)
            return false;
        for (const TCHAR C : Value)
            if (!((C >= '0' && C <= '9') || (C >= 'a' && C <= 'f')))
                return false;
        return true;
    }

    bool ReadBytes(const FString& Path, int32 Limit, TArray<uint8>& Bytes)
    {
        const int64 Size = IFileManager::Get().FileSize(*Path);
        return Size > 0 && Size <= Limit && FFileHelper::LoadFileToArray(Bytes, *Path) && Bytes.Num() == Size;
    }

    TSharedPtr<FJsonObject> ReadObject(TConstArrayView<uint8> Bytes)
    {
        const FUTF8ToTCHAR Decoded(reinterpret_cast<const ANSICHAR*>(Bytes.GetData()), Bytes.Num());
        const FString Text(Decoded.Length(), Decoded.Get());
        TSharedPtr<FJsonObject> Value;
        return FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Text), Value) ? Value : nullptr;
    }

    FString Digest(TConstArrayView<uint8> Bytes)
    {
#if PLATFORM_WINDOWS
        uint8 Value[EVP_MAX_MD_SIZE];
        unsigned int Length = 0;
        if (EVP_Digest(Bytes.GetData(), Bytes.Num(), Value, &Length, EVP_sha256(), nullptr) == 1 && Length == 32)
            return BytesToHex(Value, Length).ToLower();
#endif
        return {};
    }

    FString ExecutableDigest(const FString& Path)
    {
#if PLATFORM_WINDOWS
        TUniquePtr<FArchive> File(IFileManager::Get().CreateFileReader(*Path));
        const int64 Size = File ? File->TotalSize() : 0;
        if (Size <= 0 || Size > 1024LL * 1024 * 1024)
            return {};
        EVP_MD_CTX* Context = EVP_MD_CTX_new();
        if (!Context)
            return {};
        ON_SCOPE_EXIT { EVP_MD_CTX_free(Context); };
        if (EVP_DigestInit_ex(Context, EVP_sha256(), nullptr) != 1)
            return {};
        TArray<uint8> Buffer;
        Buffer.SetNumUninitialized(1024 * 1024);
        for (int64 Remaining = Size; Remaining > 0;)
        {
            const int64 Count = FMath::Min(Remaining, int64(Buffer.Num()));
            File->Serialize(Buffer.GetData(), Count);
            if (File->IsError() || EVP_DigestUpdate(Context, Buffer.GetData(), Count) != 1)
                return {};
            Remaining -= Count;
        }
        uint8 Value[EVP_MAX_MD_SIZE];
        unsigned int Length = 0;
        if (EVP_DigestFinal_ex(Context, Value, &Length) == 1 && Length == 32)
            return BytesToHex(Value, Length).ToLower();
#endif
        return {};
    }

    bool IsCookedPath(const FString& Path)
    {
        return Path.StartsWith(TEXT("/Game/"), ESearchCase::CaseSensitive) && !Path.Contains(TEXT(".."))
            && !Path.Contains(TEXT("\\"));
    }
}

ABuboCookedPerformanceMode::ABuboCookedPerformanceMode()
{
    PrimaryActorTick.bCanEverTick = true;
    DefaultPawnClass = nullptr;
    bStartPlayersAsSpectators = true;
}

void ABuboCookedPerformanceMode::StartPlay()
{
    Super::StartPlay();
    FString Error;
    if (!ReadAdmission(Error))
    {
        Fail(*Error);
        return;
    }
    SetStep(EStep::Advance, 4.0);
    if (!StartAudio(PlayableStart))
        Fail(TEXT("The cooked Unreal fixture could not start its own audio component."));
}

bool ABuboCookedPerformanceMode::ReadAdmission(FString& Error)
{
#if !PLATFORM_WINDOWS || WITH_EDITOR
    Error = TEXT("The cooked fixture requires the packaged Win64 game executable.");
    return false;
#else
    const TCHAR* CommandLine = FCommandLine::Get();
    if (!FParse::Value(CommandLine, TEXT("BuboPlayerInput="), InputPath) || FPaths::IsRelative(InputPath)
        || !FParse::Value(CommandLine, TEXT("BuboResult="), ResultPath) || FPaths::IsRelative(ResultPath)
        || !FParse::Value(CommandLine, TEXT("BuboNonce="), Nonce) || !IsLowerHex(Nonce, 32)
        || !FParse::Value(CommandLine, TEXT("BuboBasisSha256="), BasisDigest) || !IsLowerHex(BasisDigest, 64)
        || !FParse::Value(CommandLine, TEXT("BuboPlayerSha256="), PlayerDigest) || !IsLowerHex(PlayerDigest, 64)
        || IFileManager::Get().FileExists(*ResultPath))
    {
        Error = TEXT("Launch the cooked fixture through the guarded runner with a fresh result path.");
        return false;
    }
    PlayerExecutable = FPlatformProcess::ExecutablePath();
    TArray<uint8> BasisBytes, RouteBytes, Curves;
    if (ExecutableDigest(PlayerExecutable) != PlayerDigest
        || !ReadBytes(FPaths::Combine(InputPath, TEXT("basis.json")), DocumentLimit, BasisBytes)
        || Digest(BasisBytes) != BasisDigest)
    {
        Error = TEXT("The exact running executable or packaged fixture basis changed.");
        return false;
    }
    const auto Basis = ReadObject(BasisBytes);
    if (!Basis || !ReadBytes(FPaths::Combine(InputPath, TEXT("routes.json")), DocumentLimit, RouteBytes)
        || Digest(RouteBytes) != Basis->GetStringField(TEXT("routesSha256"))
        || !ReadBytes(FPaths::Combine(InputPath, TEXT("curves.json")), CurvesLimit, Curves)
        || Digest(Curves) != Basis->GetStringField(TEXT("curvesSha256")))
    {
        Error = TEXT("The cooked fixture routes or converted curves differ from the basis.");
        return false;
    }

    const auto Routes = ReadObject(RouteBytes);
    const FEngineVersion& Version = FEngineVersion::Current();
    EngineVersion = FString::Printf(TEXT("%u.%u.%u"), Version.GetMajor(), Version.GetMinor(), Version.GetPatch());
    if (!Routes || EngineVersion != Basis->GetStringField(TEXT("engineVersion"))
        || !FPlatformProperties::RequiresCookedData()
        || !IsCookedPath(Basis->GetStringField(TEXT("mesh"))) || !IsCookedPath(Basis->GetStringField(TEXT("body"))))
    {
        Error = TEXT("The cooked game or its exact imported asset paths differ from the reviewed basis.");
        return false;
    }
    const TSharedPtr<FJsonObject>* AudioBasis = nullptr;
    if (!Basis->TryGetObjectField(TEXT("audio"), AudioBasis) || !AudioBasis || !AudioBasis->IsValid()
        || (*AudioBasis)->GetStringField(TEXT("object")) != SoundObject
        || !IsLowerHex((*AudioBasis)->GetStringField(TEXT("sha256")), 64)
        || (*AudioBasis)->GetIntegerField(TEXT("rate")) != Rate || (*AudioBasis)->GetIntegerField(TEXT("frames")) != SoundFrames
        || (*AudioBasis)->GetIntegerField(TEXT("playableStart")) != PlayableStart
        || (*AudioBasis)->GetIntegerField(TEXT("playableEnd")) != PlayableEnd)
    {
        Error = TEXT("The packaged fixture lacks its verified cooked PCM admission.");
        return false;
    }
    Wave = LoadObject<USoundWave>(nullptr, SoundObject);
    const float PlatformRate = Wave ? Wave->GetSampleRateForCurrentPlatform() : 0;
    const float CookedRate = PlatformRate > 0 ? PlatformRate : (Wave ? float(Wave->GetImportedSampleRate()) : 0);
    if (!Wave || Wave->NumChannels != 1 || !FMath::IsNearlyEqual(CookedRate, float(Rate), 0.01f)
        || Wave->GetSoundAssetCompressionType() != ESoundAssetCompressionType::PCM
        || Wave->IsLooping() || !FMath::IsFinite(Wave->GetDuration())
        || FMath::RoundToInt(double(Wave->GetDuration()) * Rate) != SoundFrames)
    {
        Error = TEXT("The cooked Unreal wave lost the verified mono PCM sample clock or format.");
        return false;
    }
    Observations = MakeShared<FJsonObject>();
    const FString CurvesDigest = Basis->GetStringField(TEXT("curvesSha256"));
    auto VerifyCurves = [&CurvesDigest](TConstArrayView<uint8> Bytes) { return Digest(Bytes) == CurvesDigest; };
    return Face.Prepare(GetWorld(), *Basis, *Routes, Curves, VerifyCurves, *Observations, Error);
#endif
}

bool ABuboCookedPerformanceMode::StartAudio(int32 SourceSample)
{
    Audio = NewObject<UAudioComponent>(this);
    if (!Audio || !Wave)
        return false;
    Audio->bAutoActivate = false;
    Audio->bAutoDestroy = false;
    Audio->bAllowSpatialization = false;
    Audio->SetSound(Wave);
    AddInstanceComponent(Audio);
    Audio->RegisterComponent();
    const uint32 Generation = ++SoundGeneration;
    const TWeakObjectPtr<ABuboCookedPerformanceMode> WeakThis(this);
    AudioDelegate = Audio->OnAudioPlaybackPercentNative.AddLambda(
        [WeakThis, Generation](const UAudioComponent* Source, const USoundWave* PlayingWave, float Percent)
        {
            auto Dispatch = [WeakThis, Generation, Source, PlayingWave, Percent]()
            {
                if (auto* Self = WeakThis.Get())
                    Self->ReceivePercent(Generation, Source, PlayingWave, Percent);
            };
            if (IsInGameThread())
                Dispatch();
            else
                AsyncTask(ENamedThreads::GameThread, MoveTemp(Dispatch));
        });
    FirstCallback = 0;
    Latest = SourceSample;
    PlaybackStartedAt = FPlatformTime::Seconds();
    Audio->Play(float(double(SourceSample) / Rate));
    return Audio->GetPlayState() == EAudioComponentPlayState::Playing;
}

bool ABuboCookedPerformanceMode::StopAudio()
{
    ++SoundGeneration;
    if (!Audio)
        return true;
    UAudioComponent* Previous = Audio;
    Audio = nullptr;
    Previous->OnAudioPlaybackPercentNative.Remove(AudioDelegate);
    AudioDelegate.Reset();
    Previous->Stop();
    const bool Stopped = Previous->GetPlayState() == EAudioComponentPlayState::Stopped;
    Previous->DestroyComponent();
    return Stopped;
}

void ABuboCookedPerformanceMode::SetStep(EStep Next, double Seconds)
{
    Step = Next;
    Deadline = FPlatformTime::Seconds() + Seconds;
}

void ABuboCookedPerformanceMode::ReceivePercent(uint32 Generation, const UAudioComponent* Source,
                                                const USoundWave* PlayingWave, float Percent)
{
    if (Generation != SoundGeneration || Source != Audio.Get() || PlayingWave != Wave.Get())
    {
        ++RejectedCallbacks;
        return;
    }
    if (!FMath::IsFinite(Percent) || Percent < 0 || Percent > 1)
    {
        Fail(TEXT("Unreal emitted an invalid native audio playback percentage."));
        return;
    }
    const int32 SourceSample = FMath::RoundToInt(double(Percent) * SoundFrames);
    if (Step == EStep::PauseSettling || Step == EStep::PauseHeld)
    {
        PausedMeter = FMath::Max(PausedMeter, SourceSample);
        return;
    }
    if (Step != EStep::Advance && Step != EStep::Resume && Step != EStep::Seek)
        return;
    if (FirstCallback == 0)
    {
        // A mixer can emit a zero progress sentinel on startup. Its first real position
        // must already be at the requested offset, rather than catching up from sample zero.
        if (SourceSample == 0)
            return;
        const int32 ExpectedStart = Step == EStep::Seek ? SeekStart : PlayableStart;
        if (SourceSample < ExpectedStart - 1 || SourceSample > ExpectedStart + MaxCallbackSamples)
        {
            Fail(TEXT("The first native playback sample did not start at the requested source offset."));
            return;
        }
        FirstCallback = SourceSample;
        if (Step == EStep::Seek)
            SeekFirstSample = SourceSample;
    }
    if (SourceSample <= Latest || (Step == EStep::Resume && SourceSample <= PauseHoldReference))
        return;
    if (SourceSample >= PlayableEnd || SourceSample - Latest > MaxCallbackSamples)
    {
        Fail(TEXT("Native audio playback crossed the playable range or its callback budget."));
        return;
    }
    if (Step == EStep::Advance && !Advancing.IsEmpty())
        CallbackResolution = FMath::Max(CallbackResolution, SourceSample - Latest);
    // Use an engine-observed source position, not a render delta, to drive the cooked facial receiver.
    Latest = SourceSample;
    if (!Face.Present(SourceSample - PlayableStart))
    {
        Fail(TEXT("The cooked face did not follow the observed engine audio clock."));
        return;
    }
    if (Step == EStep::Advance && Advancing.Num() < 3)
        Advancing.Add(SourceSample);
    else if (Step == EStep::Resume && ResumedSample == 0)
        ResumedSample = SourceSample;
    else if (Step == EStep::Seek && SeekSample == 0)
    {
        SeekElapsedMs = (FPlatformTime::Seconds() - PlaybackStartedAt) * 1000.0;
        if (SeekElapsedMs <= 0 || SeekElapsedMs > SeekDeadlineSeconds * 1000.0)
        {
            Fail(TEXT("Native seek progression arrived too late to distinguish it from replay from sample zero."));
            return;
        }
        SeekSample = SourceSample;
    }
}

void ABuboCookedPerformanceMode::Tick(float DeltaSeconds)
{
    Super::Tick(DeltaSeconds);
    const bool Expired = FPlatformTime::Seconds() >= Deadline;
    switch (Step)
    {
    case EStep::Advance:
        if (Advancing.Num() == 3)
        {
            PauseSample = Latest;
            PausedMeter = Latest;
            SetStep(EStep::PauseSettling, 0.10);
            Audio->SetPaused(true);
            return;
        }
        break;
    case EStep::PauseSettling:
        if (Expired && Audio->GetPlayState() == EAudioComponentPlayState::Paused)
        {
            PauseHoldReference = PausedMeter;
            SetStep(EStep::PauseHeld, 0.15);
            return;
        }
        break;
    case EStep::PauseHeld:
        if (Expired && Audio->GetPlayState() == EAudioComponentPlayState::Paused && PausedMeter == PauseHoldReference
            && Latest == PauseSample && PauseHoldReference - PauseSample <= CallbackResolution)
        {
            bPaused = true;
            SetStep(EStep::Resume, 4.0);
            Audio->SetPaused(false);
            return;
        }
        break;
    case EStep::Resume:
        if (ResumedSample > PauseSample && Audio->GetPlayState() == EAudioComponentPlayState::Playing)
        {
            const uint32 PreviousGeneration = SoundGeneration;
            const UAudioComponent* PreviousSource = Audio.Get();
            SetStep(EStep::Seek, SeekDeadlineSeconds);
            if (!StopAudio() || !StartAudio(SeekStart))
            {
                Fail(TEXT("Unreal failed to stop and restart the cooked wave from the exact selected offset."));
                return;
            }
            // Inject one retired callback through the same boundary used by queued mixer callbacks.
            const int32 Rejected = RejectedCallbacks;
            const int32 BeforeStale = Latest;
            ReceivePercent(PreviousGeneration, PreviousSource, Wave.Get(), 0.9f);
            bStaleRejected = RejectedCallbacks == Rejected + 1 && Latest == BeforeStale;
            if (!bStaleRejected)
                Fail(TEXT("A stale audio callback reached the replacement source."));
            return;
        }
        break;
    case EStep::Seek:
        if (SeekSample > SeekStart && Audio->GetPlayState() == EAudioComponentPlayState::Playing)
        {
            const uint32 PreviousGeneration = SoundGeneration;
            const UAudioComponent* PreviousSource = Audio.Get();
            CancelSample = Latest;
            SetStep(EStep::Cancelled, 0.20);
            const bool Stopped = StopAudio();
            const int32 Rejected = RejectedCallbacks;
            ReceivePercent(PreviousGeneration, PreviousSource, Wave.Get(), 0.9f);
            bStaleRejected = bStaleRejected && RejectedCallbacks == Rejected + 1 && Latest == CancelSample;
            bCancelled = Stopped && bStaleRejected && Face.Retire(*Observations);
            if (!bCancelled)
                Fail(TEXT("Cancelling cooked playback left a source or stale face binding active."));
            return;
        }
        break;
    case EStep::Cancelled:
        if (Expired && bCancelled && !Audio && Latest == CancelSample)
        {
            Finish();
            return;
        }
        break;
    case EStep::Inactive:
    case EStep::Done:
        return;
    }
    if (Expired)
        Fail(TEXT("The Unreal audio device did not produce the required native progress, pause or seek evidence."));
}

void ABuboCookedPerformanceMode::Finish()
{
    if (!bPaused || !bCancelled || !bStaleRejected || CallbackResolution <= 0
        || ResumedSample - PauseSample > MaxCallbackSamples || SeekSample - SeekStart > MaxCallbackSamples
        || SeekFirstSample < SeekStart - 1 || SeekFirstSample > SeekSample
        || SeekElapsedMs <= 0 || SeekElapsedMs > SeekDeadlineSeconds * 1000.0)
    {
        Fail(TEXT("Packaged audio observations were incomplete or exceeded the fixture callback resolution."));
        return;
    }
    TArray<uint8> BasisBytes;
    if (ExecutableDigest(PlayerExecutable) != PlayerDigest
        || !ReadBytes(FPaths::Combine(InputPath, TEXT("basis.json")), DocumentLimit, BasisBytes)
        || Digest(BasisBytes) != BasisDigest)
    {
        Fail(TEXT("The cooked fixture executable or admitted basis changed during playback."));
        return;
    }

    TArray<TSharedPtr<FJsonValue>> Samples;
    for (const int32 Sample : Advancing)
        Samples.Add(MakeShared<FJsonValueNumber>(Sample));
    Observations->SetArrayField(TEXT("advancingSamples"), Samples);
    Observations->SetNumberField(TEXT("audioRate"), Rate);
    Observations->SetNumberField(TEXT("audioChannels"), Wave->NumChannels);
    Observations->SetNumberField(TEXT("soundFrames"), SoundFrames);
    Observations->SetNumberField(TEXT("playableStart"), PlayableStart);
    Observations->SetNumberField(TEXT("playableEnd"), PlayableEnd);
    Observations->SetNumberField(TEXT("pauseSample"), PauseSample);
    Observations->SetNumberField(TEXT("resumedSample"), ResumedSample);
    Observations->SetNumberField(TEXT("seekStart"), SeekStart);
    Observations->SetNumberField(TEXT("seekFirstSample"), SeekFirstSample);
    Observations->SetNumberField(TEXT("seekElapsedMs"), SeekElapsedMs);
    Observations->SetNumberField(TEXT("seekSample"), SeekSample);
    Observations->SetNumberField(TEXT("cancelSample"), CancelSample);
    Observations->SetNumberField(TEXT("callbackResolutionSamples"), CallbackResolution);
    Observations->SetBoolField(TEXT("audioPaused"), bPaused);
    Observations->SetBoolField(TEXT("audioCancelled"), bCancelled);
    Observations->SetBoolField(TEXT("staleCallbacksRejected"), bStaleRejected);

    const auto Report = MakeShared<FJsonObject>();
    Report->SetStringField(TEXT("schemaVersion"), TEXT("bubo-unreal-player-qualification/v1"));
    Report->SetStringField(TEXT("nonce"), Nonce);
    Report->SetStringField(TEXT("basisSha256"), BasisDigest);
    Report->SetStringField(TEXT("executableSha256"), PlayerDigest);
    Report->SetStringField(TEXT("engineVersion"), EngineVersion);
    Report->SetStringField(TEXT("platform"), TEXT("Win64"));
    Report->SetObjectField(TEXT("observations"), Observations);
    FString Json;
    if (!FJsonSerializer::Serialize(Report, TJsonWriterFactory<>::Create(&Json))
        || !FFileHelper::SaveStringToFile(Json, *ResultPath, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM,
                                          &IFileManager::Get(), FILEWRITE_NoReplaceExisting))
    {
        Fail(TEXT("Could not create the fresh native packaged qualification report."));
        return;
    }
    Step = EStep::Done;
    FPlatformMisc::RequestExitWithStatus(false, 0);
}

void ABuboCookedPerformanceMode::Fail(const TCHAR* Reason)
{
    if (Step == EStep::Done)
        return;
    Step = EStep::Done;
    StopAudio();
    Face.Cleanup();
    UE_LOG(LogTemp, Error, TEXT("Bubo cooked qualification: %s"), Reason);
    FPlatformMisc::RequestExitWithStatus(false, 1);
}

void ABuboCookedPerformanceMode::EndPlay(const EEndPlayReason::Type EndPlayReason)
{
    Step = EStep::Done;
    StopAudio();
    Face.Cleanup();
    Super::EndPlay(EndPlayReason);
}

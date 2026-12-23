#pragma once

#include "CoreMinimal.h"
#include "CookedFaceProbe.h"
#include "GameFramework/GameModeBase.h"
#include "BuboCookedPerformanceMode.generated.h"

class FJsonObject;
class UAudioComponent;
class USoundWave;

UCLASS()
class ABuboCookedPerformanceMode : public AGameModeBase
{
    GENERATED_BODY()

public:
    ABuboCookedPerformanceMode();
    virtual void StartPlay() override;
    virtual void Tick(float DeltaSeconds) override;
    virtual void EndPlay(const EEndPlayReason::Type EndPlayReason) override;

private:
    enum class EStep : uint8 { Inactive, Advance, PauseSettling, PauseHeld, Resume, Seek, Cancelled, Done };

    bool ReadAdmission(FString& Error);
    bool StartAudio(int32 SourceSample);
    bool StopAudio();
    void ReceivePercent(uint32 Generation, const UAudioComponent* Source, const USoundWave* PlayingWave, float Percent);
    void SetStep(EStep Next, double Seconds);
    void Fail(const TCHAR* Reason);
    void Finish();

    UPROPERTY(Transient) TObjectPtr<UAudioComponent> Audio = nullptr;
    UPROPERTY(Transient) TObjectPtr<USoundWave> Wave = nullptr;

    FCookedFaceProbe Face;
    TSharedPtr<FJsonObject> Observations;
    FString Nonce, BasisDigest, PlayerDigest, PlayerExecutable, InputPath, ResultPath, EngineVersion;
    TArray<int32> Advancing;
    FDelegateHandle AudioDelegate;
    EStep Step = EStep::Inactive;
    double Deadline = 0, PlaybackStartedAt = 0, SeekElapsedMs = 0;
    uint32 SoundGeneration = 0;
    int32 FirstCallback = 0, Latest = 0, PauseSample = 0, PausedMeter = 0, PauseHoldReference = 0;
    int32 ResumedSample = 0, SeekFirstSample = 0, SeekSample = 0, CancelSample = 0, CallbackResolution = 0;
    int32 RejectedCallbacks = 0;
    bool bCancelled = false, bStaleRejected = false, bPaused = false;
};

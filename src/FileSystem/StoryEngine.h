#pragma once
#include "BehaviorEngine.h"
#include <map>
#include <mutex>
#include <string>
#include <vector>
#include <windows.h>

class StoryEngine
{
public:
    struct ReaderProfile
    {
        std::string kind = "text";
        std::string role = "reader";
        bool known = false;
    };

    static constexpr size_t ViewSize = 524288;
    static constexpr size_t MaxEdit = 32 * 1024 * 1024;
    StoryEngine(std::wstring state, std::wstring assets, std::wstring profiles);
    ~StoryEngine();
    ReaderProfile GetProfile(const std::string& image) const;
    std::string Snapshot(const std::string& kind, const std::string& caller,
                         const std::string& role = "reader", bool qualified = true);
    void ApplyEdit(const std::string& kind, const std::string& bytes);
    void Reset();
    std::string GetStatus();
    static std::string DetectFormat(const std::string& bytes);
    static std::string ToUtf8(const std::wstring& text);
    static std::wstring ToWide(const std::string& text);

private:
    struct State
    {
        unsigned long long revision = 0, generation = 0;
        int tone = 0;
        std::vector<std::string> history;
        std::map<std::string, unsigned long long> visits;
        std::string last = "nobody", message, picture, audio, video, editKind;
        std::string submitted, pendingPicture, textReply, textView;
        BehaviorState behavior;
    };

    std::wstring root_, assets_, profiles_;
    HANDLE mutex_ = nullptr;
    ULONG_PTR graphics_ = 0;
    std::mutex visitsMutex_;

    struct Receipt
    {
        ULONGLONG accessed;
        std::string bytes;
    };

    std::map<std::string, Receipt> receipts_;
    std::string observedState_;
    State LoadState();
    void SaveState(const State& state);
    std::string RenderPicture(const State&, unsigned long long count, const BehaviorDecision& decision);
};

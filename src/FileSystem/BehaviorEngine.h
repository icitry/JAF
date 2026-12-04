#pragma once
#include <string>

struct BehaviorState
{
    std::string epoch;
    std::string action = "ordinary";
    unsigned long long episode = 0;
    unsigned long long edits = 0;
    int remaining = 0;
    int pressure = 0;
    int favors = 0;
    bool imagePending = false;
};

struct BehaviorDecision
{
    std::string key;
    std::string action;
    std::string claim;
    std::string line;
    std::string effect;
};

class BehaviorEngine
{
public:
    static BehaviorDecision Describe(const BehaviorState& state, const std::string& role = "reader");
    static BehaviorDecision Visit(BehaviorState& state, const std::string& kind, const std::string& role,
                                  int tone = 0);
    static std::string Edited(BehaviorState& state, const std::string& kind, int tone, int courtesy = 0);
    static void Repaired(BehaviorState& state);
    static void Normalize(BehaviorState& state);

private:
    static void Start(BehaviorState& state, const std::string& action, int remaining);
};

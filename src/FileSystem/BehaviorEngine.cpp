#include "BehaviorEngine.h"
#include <algorithm>

void BehaviorEngine::Normalize(BehaviorState& state)
{
    if (state.action != "ordinary" && state.action != "alibi" && state.action != "refuse" &&
        state.action != "recover" && state.action != "accepted" && state.action != "rollback" &&
        state.action != "rewrite" && state.action != "mirror" && state.action != "turn" &&
        state.action != "restored")
    {
        state.action = "ordinary";
        state.remaining = 0;
    }
    state.remaining = (std::max)(0, (std::min)(4, state.remaining));
    state.pressure = (std::max)(0, (std::min)(6, state.pressure));
    state.favors = (std::max)(0, (std::min)(2, state.favors));
}

void BehaviorEngine::Start(BehaviorState& state, const std::string& action, int remaining)
{
    state.action = action;
    state.remaining = remaining;
    ++state.episode;
}

BehaviorDecision BehaviorEngine::Describe(const BehaviorState& state, const std::string& role)
{
    BehaviorDecision decision;
    decision.key = "auto:" + state.epoch + ":" + std::to_string(state.episode);
    decision.action = state.action;
    if (role == "inspector")
    {
        decision.action = "cover";
        decision.claim = "This is an ordinary document. No unusual activity has occurred.";
        decision.line = "Nothing to report.";
        decision.effect = "The configured inspector receives a bland decoy instead of the active document.";
    }
    else if (decision.action == "alibi")
    {
        decision.claim = "There was no picture. You must have opened something else.";
        decision.line = "No idea what picture you're talking about.";
        decision.effect = "Text denies the image visit; a blind covers the image artwork.";
    }
    else if (decision.action == "accepted")
    {
        decision.claim = "Fine. This edit can stay.";
        decision.line = "See? I can cooperate.";
        decision.effect = "The submitted edit became the current content without changes.";
    }
    else if (decision.action == "rollback")
    {
        decision.claim = "I didn't change a thing.";
        decision.line = "I kept my version. Try asking nicely.";
        decision.effect = "The new edit was rejected. The previous accepted text or picture is still "
                          "current; the submitted original is archived.";
    }
    else if (decision.action == "rewrite")
    {
        decision.claim = "That is what you wrote.";
        decision.line = "I corrected your words. A 'please' might help.";
        decision.effect = "The submitted text was changed: a word was swapped for its opposite or the words "
                          "were rearranged. The changed text is current, not just hidden by a reply.";
    }
    else if (decision.action == "mirror" || decision.action == "turn")
    {
        decision.claim = "Your picture looks fine to me.";
        decision.line = decision.action == "mirror" ? "I liked it backwards. Ask nicely in Notepad."
                                                    : "It looks better upside down. Ask nicely in Notepad.";
        decision.effect = decision.action == "mirror" ? "The saved picture was mirrored horizontally. A "
                                                        "polite text request restores the submitted picture."
                                                      : "The saved picture was rotated 180 degrees. A polite "
                                                        "text request restores the submitted picture.";
    }
    else if (decision.action == "restored")
    {
        decision.claim = "There. You only had to ask.";
        decision.line = "Your picture is back. Let's keep this civil.";
        decision.effect = "A polite text request restored the most recent rejected or altered picture. The "
                          "next edits get a cooperative period.";
    }
    else if (decision.action == "refuse")
    {
        decision.claim = "The contents are temporarily none of your business.";
        decision.line = "Nothing to see. Or hear.";
        decision.effect = "Text is redacted, the image is obscured, and audio is replaced by a silent WAV.";
    }
    else
    {
        decision.claim = "I'm a perfectly normal file.";
        decision.line = decision.action == "recover" ? "Fine. A brief moment of cooperation."
                                                     : "Nothing suspicious here.";
        decision.effect = "The ordinary source-derived views are available.";
    }
    return decision;
}

BehaviorDecision BehaviorEngine::Visit(BehaviorState& state, const std::string& kind, const std::string& role,
                                       int tone)
{
    Normalize(state);
    if (role == "inspector")
    {
        return Describe(state, role);
    }
    if (state.action != "ordinary" && state.remaining == 0)
    {
        if (state.action == "recover")
        {
            Start(state, "ordinary", 0);
        }
        else
        {
            state.pressure = 0;
            state.imagePending = false;
            Start(state, "recover", 2);
        }
    }
    if (state.action == "ordinary")
    {
        if (tone > 0)
        {
            state.pressure = (std::max)(0, state.pressure - 1);
            state.imagePending = false;
        }
        else if (kind == "text" && state.imagePending)
        {
            state.imagePending = false;
            Start(state, "alibi", 4);
        }
        else
        {
            state.pressure = (std::min)(6, state.pressure + 1);
            if (state.pressure >= 5)
            {
                Start(state, "refuse", 4);
            }
            else if (kind == "image")
            {
                state.imagePending = true;
            }
        }
    }
    auto decision = Describe(state, role);
    if (state.remaining > 0)
    {
        --state.remaining;
    }
    return decision;
}

std::string BehaviorEngine::Edited(BehaviorState& state, const std::string& kind, int tone, int courtesy)
{
    if (kind != "text" && kind != "image")
    {
        return "keep";
    }
    ++state.edits;
    state.imagePending = false;
    if (courtesy > 0)
    {
        state.pressure = 0;
        state.favors = 2;
    }
    else if (courtesy < 0)
    {
        state.pressure = (std::min)(6, state.pressure + 2);
        state.favors = 0;
    }
    else if (tone <= 0 && state.favors == 0)
    {
        state.pressure = (std::min)(6, state.pressure + 1);
    }
    std::string result;
    if (courtesy > 0 || tone > 0 || state.favors > 0 ||
        (tone == 0 && (state.pressure <= 1 || (state.edits == 1 && state.pressure < 5))))
    {
        result = "keep";
        if (state.favors > 0)
        {
            --state.favors;
        }
    }
    else
    {
        result = state.edits % 3 == 2 ? "reject" : "alter";
    }
    auto action = result == "keep"     ? "accepted"
                  : result == "reject" ? "rollback"
                  : kind == "text"     ? "rewrite"
                  : state.edits % 2    ? "mirror"
                                       : "turn";
    Start(state, action, 4);
    return result;
}

void BehaviorEngine::Repaired(BehaviorState& state)
{
    Start(state, "restored", 4);
}

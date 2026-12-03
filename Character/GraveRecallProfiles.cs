using System;
using System.Collections.Generic;

namespace ServerManager;

// The tombstone only stores the native character ID. Conflicting imported saves must
// never cause graves from a different account (or a namesake) to be moved.
internal sealed class GraveRecallProfiles
{
    private readonly CharacterIdentity _target;
    private readonly long _activeId;
    private readonly bool _wholeAccount;
    private readonly HashSet<long> _selected = new();
    private readonly HashSet<long> _others = new();
    private bool _activeConfirmed;

    internal GraveRecallProfiles(CharacterIdentity target, long activeId, bool wholeAccount)
    {
        _target = target;
        _activeId = activeId;
        _wholeAccount = wholeAccount;
    }

    internal void Observe(CharacterIdentity identity, long id)
    {
        if (id == 0) return;
        bool exact = _target.EqualsIdentity(identity);
        if (exact && id == _activeId) _activeConfirmed = true;
        if (_wholeAccount ? identity.AccountId == _target.AccountId : exact && id == _activeId)
            _selected.Add(id);
        else
            _others.Add(id);
    }

    internal HashSet<long> GetVerifiedIds()
    {
        if (!_activeConfirmed || _selected.Overlaps(_others))
            throw new CharacterProtocolException("Grave owner IDs are missing or appear under conflicting profiles.");
        return _selected;
    }
}

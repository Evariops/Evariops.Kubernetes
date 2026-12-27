using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes;

/// <summary>
/// Finds the members of an object by name, for another state of the same object read in its own order. Both come from one
/// codec, so the member looked for is most often the next. A small object is scanned each time, which costs less than to
/// keep a place in it. A large one whose members come in another order, as a dictionary built again gives them, gets an
/// index: scanned for each of its names, 4,000 keys took 230 ms.
/// </summary>
internal struct ObjectMembers
{
    private const int Small = 16;
    private const int Ahead = 8;
    private const int ScansBeforeIndex = 8;

    private readonly SimdJsonElement _value;
    private readonly int _count;
    private SimdJsonObjectEnumerator _next;
    private bool _holds;
    private bool _ended;
    private int _scans;

    // The index: the members in their order, the first of each bucket (from 1, 0 for none), the next in its bucket.
    private SimdJsonProperty[]? _members;
    private int[] _buckets;
    private int[] _chain;

    /// <summary>The members of <paramref name="value"/>; none when it is not an object.</summary>
    public ObjectMembers(SimdJsonElement value)
    {
        _value = value;
        _count = value.ValueKind == SimdJsonValueKind.Object ? value.GetPropertyCount() : -1;
        _next = _count > Small ? value.EnumerateObject() : default;
        _buckets = _chain = [];
    }

    /// <summary>The members of <paramref name="value"/>, looked for from the current one of <paramref name="at"/> on.</summary>
    public ObjectMembers(SimdJsonElement value, SimdJsonObjectEnumerator at, bool ended)
        : this(value)
    {
        _next = at;
        _holds = !ended;
        _ended = ended;
    }

    public bool TryGet(ReadOnlySpan<byte> name, out SimdJsonElement value)
    {
        if (_count <= Small)
        {
            if (_count > 0)
            {
                return _value.TryGetProperty(name, out value);
            }
            value = default;
            return false;
        }
        if (_members is not null)
        {
            return TryGetIndexed(name, out value);
        }
        if (!_holds && !_ended)
        {
            _holds = _next.MoveNext();
            _ended = !_holds;
        }
        if (_holds)
        {
            if (Is(_next.Current, name, out value))
            {
                _holds = false;
                return true;
            }
            // A few members came or went.
            SimdJsonObjectEnumerator ahead = _next;
            for (int i = 0; i < Ahead && ahead.MoveNext(); i++)
            {
                if (Is(ahead.Current, name, out value))
                {
                    _next = ahead;
                    _holds = false;
                    return true;
                }
            }
        }
        if (_scans++ < ScansBeforeIndex)
        {
            return _value.TryGetProperty(name, out value);
        }
        Index();
        return TryGetIndexed(name, out value);
    }

    private static bool Is(SimdJsonProperty member, ReadOnlySpan<byte> name, out SimdJsonElement value)
    {
        if (member.NameEquals(name))
        {
            value = member.Value;
            return true;
        }
        value = default;
        return false;
    }

    private void Index()
    {
        var members = new SimdJsonProperty[_count];
        _chain = new int[_count];
        _buckets = new int[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)_count)];
        int i = 0;
        foreach (SimdJsonProperty member in _value.EnumerateObject())
        {
            members[i] = member;
            ref int first = ref _buckets[Bucket(member.Utf8Name)];
            _chain[i] = first;
            first = ++i;
        }
        _members = members;
    }

    private readonly bool TryGetIndexed(ReadOnlySpan<byte> name, out SimdJsonElement value)
    {
        for (int i = _buckets[Bucket(name)]; i > 0; i = _chain[i - 1])
        {
            if (Is(_members![i - 1], name, out value))
            {
                return true;
            }
        }
        value = default;
        return false;
    }

    private readonly int Bucket(ReadOnlySpan<byte> name)
    {
        var hash = new HashCode();
        hash.AddBytes(name);
        return hash.ToHashCode() & (_buckets.Length - 1);
    }
}

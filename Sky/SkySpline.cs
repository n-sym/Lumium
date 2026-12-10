using System;
using System.Collections.Generic;

namespace RadianceCascadesTML.Sky;

/// <summary>
/// How the tangent at a key is derived. The default (<see cref="AutoMonotone"/>) is a
/// Steffen monotone cubic: it can never overshoot between two keys, so an ambient floor
/// of 0.02 next to a noon value of 1.60 cannot dip negative at 04:00 (which would make
/// the sky NaN/black). The rest are Unity-AnimationCurve-equivalent modes.
/// </summary>
public enum TangentMode
{
    AutoMonotone = 0,
    CatmullRom = 1,
    FreeSmooth = 2,
    Broken = 3,
    Linear = 4,
    Constant = 5,
}

[Serializable]
public struct SplineKey
{
    public float Time;       // [0, 24) hours
    public float Value;
    public float InTangent;  // dValue / dTime
    public float OutTangent; // dValue / dTime
    public TangentMode Mode;

    public SplineKey(float time, float value, TangentMode mode = TangentMode.AutoMonotone,
        float inTan = 0f, float outTan = 0f)
    {
        Time = Wrap(time);
        Value = value;
        InTangent = inTan;
        OutTangent = outTan;
        Mode = mode;
    }

    /// <summary>Wrap an hour value into [0, 24).</summary>
    public static float Wrap(float hours)
    {
        float w = hours % 24f;
        if (w < 0f) w += 24f;
        // -0f and values that round to 24 both normalise to 0
        if (w >= 24f) w = 0f;
        return w;
    }
}

/// <summary>
/// A 24-hour periodic cubic Hermite track.
///
/// Periodicity is not a special case bolted on at the ends: the segment list wraps
/// (last -> first is a real segment spanning midnight) and the tangent search uses the
/// wrapped neighbours, so 23:59 -> 00:00 is C1 continuous and the seam is never visible.
/// </summary>
public sealed class PeriodicSplineTrack
{
    public const float Period = 24f;

    public string Name;
    public float MinLimit;
    public float MaxLimit;
    public List<SplineKey> Keys = new();

    public PeriodicSplineTrack(string name, float minLimit, float maxLimit, params SplineKey[] initialKeys)
    {
        Name = name;
        MinLimit = minLimit;
        MaxLimit = maxLimit;
        if (initialKeys != null) Keys.AddRange(initialKeys);
        SortAndRecalculateTangents();
    }

    public int Count => Keys.Count;

    public void Clear() => Keys.Clear();

    public void AddKey(float time, float value, TangentMode mode = TangentMode.AutoMonotone)
    {
        Keys.Add(new SplineKey(time, Math.Clamp(value, MinLimit, MaxLimit), mode));
        SortAndRecalculateTangents();
    }

    public void SortAndRecalculateTangents()
    {
        Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        int n = Keys.Count;
        if (n == 0) return;
        if (n == 1)
        {
            SplineKey only = Keys[0];
            only.Value = Math.Clamp(only.Value, MinLimit, MaxLimit);
            only.InTangent = only.OutTangent = 0f;
            Keys[0] = only;
            return;
        }

        for (int i = 0; i < n; i++)
        {
            SplineKey curr = Keys[i];
            curr.Value = Math.Clamp(curr.Value, MinLimit, MaxLimit);

            if (curr.Mode == TangentMode.FreeSmooth || curr.Mode == TangentMode.Broken ||
                curr.Mode == TangentMode.Constant)
            {
                Keys[i] = curr;
                continue;
            }

            SplineKey prev = Keys[(i - 1 + n) % n];
            SplineKey next = Keys[(i + 1) % n];

            float dtPrev = curr.Time - prev.Time;
            if (dtPrev <= 0f) dtPrev += Period;

            float dtNext = next.Time - curr.Time;
            if (dtNext <= 0f) dtNext += Period;

            float sPrev = (curr.Value - prev.Value) / Math.Max(1e-4f, dtPrev);
            float sNext = (next.Value - curr.Value) / Math.Max(1e-4f, dtNext);

            float tan;
            switch (curr.Mode)
            {
                case TangentMode.Linear:
                    // Hermite with both tangents equal to the shared secant is exactly
                    // linear, so Linear needs no special case at evaluation time.
                    curr.InTangent = sPrev;
                    curr.OutTangent = sNext;
                    Keys[i] = curr;
                    continue;
                case TangentMode.CatmullRom:
                    tan = (next.Value - prev.Value) / Math.Max(1e-4f, dtPrev + dtNext);
                    break;
                default: // AutoMonotone (Steffen)
                    if (sPrev * sNext <= 0f)
                    {
                        tan = 0f;
                    }
                    else
                    {
                        float p = (sPrev * dtNext + sNext * dtPrev) / Math.Max(1e-4f, dtPrev + dtNext);
                        float absMin = Math.Min(Math.Abs(sPrev), Math.Min(Math.Abs(sNext), 0.5f * Math.Abs(p)));
                        tan = Math.Sign(sPrev) * absMin;
                    }
                    break;
            }

            curr.InTangent = tan;
            curr.OutTangent = tan;
            Keys[i] = curr;
        }
    }

    /// <summary>Index of the key that starts the segment containing <paramref name="hours24"/>.
    /// Returned index is the LEFT key; the right key is (idx + 1) % Count.</summary>
    public int SegmentIndex(float hours24)
    {
        int n = Keys.Count;
        if (n == 0) return -1;
        float t = SplineKey.Wrap(hours24);
        int idx = n - 1; // the wrap segment is the default for t < Keys[0].Time
        for (int i = 0; i < n; i++)
        {
            if (t >= Keys[i].Time) idx = i;
            else break;
        }
        return idx;
    }

    public float Evaluate(float hours24) => Evaluate(hours24, out _);

    /// <summary>Value and dValue/dTime at <paramref name="hours24"/>.</summary>
    public float Evaluate(float hours24, out float slope)
    {
        int n = Keys.Count;
        if (n == 0) { slope = 0f; return 0f; }

        float t = SplineKey.Wrap(hours24);

        if (n == 1)
        {
            slope = 0f;
            return Math.Clamp(Keys[0].Value, MinLimit, MaxLimit);
        }

        int idxA = SegmentIndex(hours24);
        int idxB = (idxA + 1) % n;
        SplineKey kA = Keys[idxA];
        SplineKey kB = Keys[idxB];

        if (kA.Mode == TangentMode.Constant)
        {
            slope = 0f;
            return Math.Clamp(kA.Value, MinLimit, MaxLimit);
        }

        float span = kB.Time - kA.Time;
        if (span <= 0f) span += Period;

        float localT = t - kA.Time;
        if (localT < 0f) localT += Period;

        float u = Math.Clamp(localT / Math.Max(1e-4f, span), 0f, 1f);

        // Linear segment when either end asks for it: exact straight line, and the
        // slope is the secant (used when a key is inserted on a linear stretch).
        if (kA.Mode == TangentMode.Linear || kB.Mode == TangentMode.Linear)
        {
            float d = (kB.Value - kA.Value) / Math.Max(1e-4f, span);
            slope = d;
            return Math.Clamp(kA.Value + (kB.Value - kA.Value) * u, MinLimit, MaxLimit);
        }

        float u2 = u * u;
        float u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = u3 - u2;

        float val = h00 * kA.Value
                  + h10 * span * kA.OutTangent
                  + h01 * kB.Value
                  + h11 * span * kB.InTangent;

        // derivative of the same basis, w.r.t. time
        float d00 = 6f * u2 - 6f * u;
        float d10 = 3f * u2 - 4f * u + 1f;
        float d01 = -6f * u2 + 6f * u;
        float d11 = 3f * u2 - 2f * u;
        slope = (d00 * kA.Value + d01 * kB.Value) / Math.Max(1e-4f, span)
              + d10 * kA.OutTangent + d11 * kB.InTangent;

        return Math.Clamp(val, MinLimit, MaxLimit);
    }

    /// <summary>Insert a key at <paramref name="hours24"/> without changing the curve shape
    /// at that instant (value and first derivative are preserved).</summary>
    public int InsertKeyAt(float hours24)
    {
        float t = SplineKey.Wrap(hours24);

        // Already a key there? Select it instead of stacking a duplicate.
        for (int i = 0; i < Keys.Count; i++)
            if (Math.Abs(Keys[i].Time - t) < 1e-3f) return i;

        float v = Evaluate(t);
        const float eps = 0.015f;
        Evaluate(SplineKey.Wrap(t - eps), out float sl);
        Evaluate(SplineKey.Wrap(t + eps), out float sr);
        float deriv = (sl + sr) * 0.5f;

        Keys.Add(new SplineKey(t, v, TangentMode.FreeSmooth, deriv, deriv));
        SortAndRecalculateTangents();
        for (int i = 0; i < Keys.Count; i++)
            if (Math.Abs(Keys[i].Time - t) < 1e-3f) return i;
        return -1;
    }

    /// <summary>Remove a key. Refuses to go below two keys so a track always has a curve.</summary>
    public bool RemoveKeyAt(int index)
    {
        if (index < 0 || index >= Keys.Count || Keys.Count <= 2) return false;
        Keys.RemoveAt(index);
        SortAndRecalculateTangents();
        return true;
    }

    /// <summary>Drag a key, clamped between its neighbours (0.05 h of breathing room).
    /// Times are compared on the circle so a key next to midnight can be dragged across it.
    /// Returns the key's index AFTER the re-sort: dragging can move it past another key, and
    /// a caller that keeps the old index would start editing a different key.</summary>
    public int MoveKey(int index, float time, float value)
    {
        int n = Keys.Count;
        if (index < 0 || index >= n) return index;

        float own = Keys[index].Time;

        // Signed shortest distance on the 24 h circle, in (-12, 12].
        static float Rel(float from, float to)
        {
            float d = SplineKey.Wrap(to - from);
            if (d > Period * 0.5f) d -= Period;
            return d;
        }

        float lo = 0.05f;
        float hi = Period - 0.05f;
        if (n >= 2)
        {
            float prevRel = Rel(own, Keys[(index - 1 + n) % n].Time);
            float nextRel = Rel(own, Keys[(index + 1) % n].Time);
            if (prevRel >= 0f) prevRel -= Period;   // must lie before us on the circle
            if (nextRel <= 0f) nextRel += Period;   // must lie after us
            lo = prevRel + 0.05f;
            hi = nextRel - 0.05f;
            if (hi < lo) { lo = prevRel + 0.05f; hi = lo; }
        }

        float want = Math.Clamp(Rel(own, time), lo, hi);
        SplineKey k = Keys[index];
        k.Time = SplineKey.Wrap(own + want);
        k.Value = Math.Clamp(value, MinLimit, MaxLimit);
        Keys[index] = k;
        SortAndRecalculateTangents();

        for (int i = 0; i < Keys.Count; i++)
            if (Keys[i].Time == k.Time && Keys[i].Value == k.Value) return i;
        return index;
    }

    public void SetTangent(int index, float inTan, float outTan, bool broken)
    {
        if (index < 0 || index >= Keys.Count) return;
        SplineKey k = Keys[index];
        k.Mode = broken ? TangentMode.Broken : TangentMode.FreeSmooth;
        k.InTangent = inTan;
        k.OutTangent = broken ? outTan : inTan;
        Keys[index] = k;
        SortAndRecalculateTangents();
    }

    public void SetMode(int index, TangentMode mode)
    {
        if (index < 0 || index >= Keys.Count) return;
        SplineKey k = Keys[index];
        k.Mode = mode;
        Keys[index] = k;
        SortAndRecalculateTangents();
    }

    /// <summary>Value range actually present in the keys (for the editor's auto-fit).</summary>
    public void ValueRange(out float lo, out float hi)
    {
        lo = float.MaxValue; hi = float.MinValue;
        for (int i = 0; i < Keys.Count; i++)
        {
            lo = Math.Min(lo, Keys[i].Value);
            hi = Math.Max(hi, Keys[i].Value);
        }
        if (Keys.Count == 0) { lo = MinLimit; hi = MaxLimit; }
        if (hi - lo < 1e-3f) { lo -= 0.5f; hi += 0.5f; }
    }
}

/// <summary>A colour track = three independent scalar tracks sharing a key time grid.</summary>
public sealed class PeriodicColorSplineTrack
{
    public string Name;
    public PeriodicSplineTrack R, G, B;

    public PeriodicColorSplineTrack(string name, float maxHdr = 2.5f)
    {
        Name = name;
        R = new PeriodicSplineTrack(name + ".R", 0f, maxHdr);
        G = new PeriodicSplineTrack(name + ".G", 0f, maxHdr);
        B = new PeriodicSplineTrack(name + ".B", 0f, maxHdr);
    }

    public int Count => R.Count;

    public void AddColorStop(float time, float r, float g, float b,
        TangentMode mode = TangentMode.AutoMonotone)
    {
        R.Keys.Add(new SplineKey(time, Math.Clamp(r, 0f, R.MaxLimit), mode));
        G.Keys.Add(new SplineKey(time, Math.Clamp(g, 0f, G.MaxLimit), mode));
        B.Keys.Add(new SplineKey(time, Math.Clamp(b, 0f, B.MaxLimit), mode));
    }

    public void SortAndRecalculateTangents()
    {
        R.SortAndRecalculateTangents();
        G.SortAndRecalculateTangents();
        B.SortAndRecalculateTangents();
    }

    public void Evaluate(float hours24, out float r, out float g, out float b)
    {
        r = R.Evaluate(hours24);
        g = G.Evaluate(hours24);
        b = B.Evaluate(hours24);
    }

    public void Clear()
    {
        R.Clear(); G.Clear(); B.Clear();
    }

    public int IndexAtTime(float time)
    {
        for (int i = 0; i < R.Count; i++)
            if (Math.Abs(R.Keys[i].Time - time) < 1e-3f) return i;
        return -1;
    }
}

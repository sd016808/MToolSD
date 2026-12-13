using System.Numerics;
using System.Text;

namespace MToolSD.Core.Engines.RenPy;

/// <summary>Python 物件（不執行任何程式碼，只記錄類別名稱、建構參數與狀態）。</summary>
public sealed class PyObject(string cls)
{
    public string Class { get; } = cls;
    public List<object?> Args { get; set; } = new();
    public Dictionary<string, object?> Attrs { get; } = new();
    public object? State { get; set; }

    public object? this[string name] => Attrs.TryGetValue(name, out var v) ? v : null;
    public override string ToString() => Class;
}

public sealed record PyTuple(object?[] Items);

/// <summary>
/// 安全的 pickle 讀取器（protocol 0–5）：GLOBAL/REDUCE 只會建立 <see cref="PyObject"/>，不會執行任何東西。
/// </summary>
public sealed class PickleReader(byte[] data)
{
    private int _pos;
    private readonly Stack<object?> _stack = new();
    private readonly Stack<int> _marks = new();
    private readonly Dictionary<int, object?> _memo = new();
    private static readonly object Mark = new();

    public static object? Load(byte[] data) => new PickleReader(data).Run();

    private byte U8() => data[_pos++];
    private int I32() { var v = BitConverter.ToInt32(data, _pos); _pos += 4; return v; }
    private ushort U16() { var v = BitConverter.ToUInt16(data, _pos); _pos += 2; return v; }
    private ReadOnlySpan<byte> Bytes(long n) { var s = data.AsSpan(_pos, checked((int)n)); _pos += (int)n; return s; }

    private string Line()
    {
        var end = Array.IndexOf(data, (byte)'\n', _pos);
        var s = Encoding.Latin1.GetString(data, _pos, end - _pos);
        _pos = end + 1;
        return s;
    }

    private List<object?> PopMark()
    {
        var items = new List<object?>();
        while (_stack.Count > 0)
        {
            var v = _stack.Pop();
            if (ReferenceEquals(v, Mark)) break;
            items.Add(v);
        }
        items.Reverse();
        return items;
    }

    private object? Run()
    {
        while (_pos < data.Length)
        {
            var op = U8();
            switch (op)
            {
                case 0x80: U8(); break; // PROTO
                case 0x95: _pos += 8; break; // FRAME
                case (byte)'.': return _stack.Count > 0 ? _stack.Pop() : null;
                case (byte)'(': _stack.Push(Mark); break;
                case (byte)'0': _stack.Pop(); break;
                case (byte)'1': PopMark(); break;
                case (byte)'2': _stack.Push(_stack.Peek()); break;
                case (byte)'N': _stack.Push(null); break;
                case 0x88: _stack.Push(true); break;
                case 0x89: _stack.Push(false); break;
                case (byte)'I':
                {
                    var l = Line();
                    _stack.Push(l == "01" ? true : l == "00" ? false : long.Parse(l));
                    break;
                }
                case (byte)'J': _stack.Push((long)I32()); break;
                case (byte)'K': _stack.Push((long)U8()); break;
                case (byte)'M': _stack.Push((long)U16()); break;
                case (byte)'L': _stack.Push(BigInteger.Parse(Line().TrimEnd('L'))); break;
                case 0x8A: _stack.Push(Long(Bytes(U8()))); break;
                case 0x8B: _stack.Push(Long(Bytes(I32()))); break;
                case (byte)'F': _stack.Push(double.Parse(Line(), System.Globalization.CultureInfo.InvariantCulture)); break;
                case (byte)'G':
                {
                    var b = Bytes(8).ToArray();
                    Array.Reverse(b);
                    _stack.Push(BitConverter.ToDouble(b));
                    break;
                }
                case (byte)'S': _stack.Push(UnquoteRepr(Line())); break;
                case (byte)'T': _stack.Push(Encoding.Latin1.GetString(Bytes(I32()))); break;
                case (byte)'U': _stack.Push(Encoding.Latin1.GetString(Bytes(U8()))); break;
                case (byte)'V': _stack.Push(DecodeRawUnicodeEscape(Line())); break;
                case (byte)'X': _stack.Push(Encoding.UTF8.GetString(Bytes(I32()))); break;
                case 0x8C: _stack.Push(Encoding.UTF8.GetString(Bytes(U8()))); break;
                case 0x8D: _stack.Push(Encoding.UTF8.GetString(Bytes(BitConverter.ToInt64(Bytes(8))))); break;
                case (byte)'B': _stack.Push(Bytes(I32()).ToArray()); break;
                case (byte)'C': _stack.Push(Bytes(U8()).ToArray()); break;
                case 0x8E: case 0x96: _stack.Push(Bytes(BitConverter.ToInt64(Bytes(8))).ToArray()); break;
                case (byte)']': _stack.Push(new List<object?>()); break;
                case (byte)'a': { var v = _stack.Pop(); (_stack.Peek() as List<object?>)?.Add(v); break; }
                case (byte)'e': { var items = PopMark(); (_stack.Peek() as List<object?>)?.AddRange(items); break; }
                case (byte)'l': _stack.Push(PopMark()); break;
                case (byte)')': _stack.Push(new PyTuple([])); break;
                case (byte)'t': _stack.Push(new PyTuple(PopMark().ToArray())); break;
                case 0x85: _stack.Push(new PyTuple([_stack.Pop()])); break;
                case 0x86: { var b = _stack.Pop(); var a = _stack.Pop(); _stack.Push(new PyTuple([a, b])); break; }
                case 0x87: { var c = _stack.Pop(); var b = _stack.Pop(); var a = _stack.Pop(); _stack.Push(new PyTuple([a, b, c])); break; }
                case (byte)'}': _stack.Push(new Dictionary<object, object?>()); break;
                case (byte)'d': { var d = new Dictionary<object, object?>(); var items = PopMark(); for (var i = 0; i + 1 < items.Count; i += 2) d[Key(items[i])] = items[i + 1]; _stack.Push(d); break; }
                case (byte)'s': { var v = _stack.Pop(); var k = _stack.Pop(); if (_stack.Peek() is Dictionary<object, object?> d) d[Key(k)] = v; break; }
                case (byte)'u': { var items = PopMark(); if (_stack.Peek() is Dictionary<object, object?> d) for (var i = 0; i + 1 < items.Count; i += 2) d[Key(items[i])] = items[i + 1]; break; }
                case 0x8F: _stack.Push(new List<object?>()); break;
                case 0x90: { var items = PopMark(); (_stack.Peek() as List<object?>)?.AddRange(items); break; }
                case 0x91: _stack.Push(PopMark()); break;
                case (byte)'c': { var module = Line(); var name = Line(); _stack.Push(new PyObject(module + "." + name)); break; }
                case 0x93: { var name = _stack.Pop() as string; var module = _stack.Pop() as string; _stack.Push(new PyObject(module + "." + name)); break; }
                case (byte)'R':
                {
                    var args = _stack.Pop();
                    var callable = _stack.Pop();
                    _stack.Push(Construct(callable, args));
                    break;
                }
                case 0x81: { var args = _stack.Pop(); var cls = _stack.Pop(); _stack.Push(Construct(cls, args)); break; }
                case 0x92: { _stack.Pop(); var args = _stack.Pop(); var cls = _stack.Pop(); _stack.Push(Construct(cls, args)); break; }
                case (byte)'i': { var module = Line(); var name = Line(); var items = PopMark(); _stack.Push(new PyObject(module + "." + name) { Args = items }); break; }
                case (byte)'o': { var items = PopMark(); var cls = items.Count > 0 ? items[0] : null; _stack.Push(Construct(cls, new PyTuple(items.Skip(1).ToArray()))); break; }
                case (byte)'b': { var state = _stack.Pop(); Build(_stack.Peek(), state); break; }
                case (byte)'p': _memo[int.Parse(Line())] = _stack.Peek(); break;
                case (byte)'q': _memo[U8()] = _stack.Peek(); break;
                case (byte)'r': _memo[I32()] = _stack.Peek(); break;
                case 0x94: _memo[_memo.Count] = _stack.Peek(); break;
                case (byte)'g': _stack.Push(_memo.GetValueOrDefault(int.Parse(Line()))); break;
                case (byte)'h': _stack.Push(_memo.GetValueOrDefault(U8())); break;
                case (byte)'j': _stack.Push(_memo.GetValueOrDefault(I32())); break;
                case (byte)'P': Line(); _stack.Push(null); break;
                case (byte)'Q': _stack.Pop(); _stack.Push(null); break;
                case 0x82: U8(); _stack.Push(null); break;
                case 0x83: U16(); _stack.Push(null); break;
                case 0x84: I32(); _stack.Push(null); break;
                default: throw new InvalidDataException($"pickle opcode 0x{op:X2} 不支援（位置 {_pos - 1}）");
            }
        }
        return _stack.Count > 0 ? _stack.Pop() : null;
    }

    private static object Key(object? k) => k ?? "None";

    private static object Long(ReadOnlySpan<byte> b)
    {
        if (b.Length == 0) return 0L;
        var v = new BigInteger(b, isUnsigned: false, isBigEndian: false);
        return v >= long.MinValue && v <= long.MaxValue ? (long)v : v;
    }

    private static object? Construct(object? callable, object? args)
    {
        var cls = (callable as PyObject)?.Class ?? "?";
        var list = args is PyTuple t ? t.Items.ToList() : new List<object?>();
        // copy_reg._reconstructor(cls, base, state)
        if (cls.EndsWith("_reconstructor") && list.Count > 0 && list[0] is PyObject inner)
            return new PyObject(inner.Class);
        if (cls is "__builtin__.set" or "builtins.set" or "__builtin__.frozenset" or "builtins.frozenset")
            return list.Count > 0 && list[0] is List<object?> l ? l : new List<object?>();
        if (cls is "__builtin__.object" or "builtins.object") return new PyObject("object");
        return new PyObject(cls) { Args = list };
    }

    private static void Build(object? target, object? state)
    {
        if (target is not PyObject o) return;
        o.State = state;
        void Merge(object? s)
        {
            if (s is Dictionary<object, object?> d)
                foreach (var (k, v) in d) o.Attrs[k.ToString() ?? ""] = v;
        }
        if (state is PyTuple t) foreach (var part in t.Items) Merge(part);
        else Merge(state);
    }

    private static string UnquoteRepr(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && (s[0] == '\'' || s[0] == '"')) s = s[1..^1];
        return DecodeRawUnicodeEscape(s.Replace("\\'", "'"));
    }

    private static string DecodeRawUnicodeEscape(string s)
    {
        if (!s.Contains("\\u")) return s;
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 5 < s.Length && s[i + 1] == 'u' && int.TryParse(s.AsSpan(i + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out var cp))
            {
                sb.Append((char)cp);
                i += 5;
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }
}

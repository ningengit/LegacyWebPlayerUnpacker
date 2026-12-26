using System.Buffers.Binary;

namespace Unity3DExtractor.Core.Compression;

public static class LzmaDecoder
{
    private const uint MaxDictionarySize = 256u * 1024u * 1024u;
    private const uint NumStates = 12;
    private const int NumPosStatesBitsMax = 4;
    private const uint NumPosStatesMax = 1u << NumPosStatesBitsMax;
    private const int NumLowLenBits = 3;
    private const int NumMidLenBits = 3;
    private const int NumHighLenBits = 8;
    private const uint NumLowLenSymbols = 1u << NumLowLenBits;
    private const uint NumMidLenSymbols = 1u << NumMidLenBits;
    private const uint MatchMinLen = 2;
    private const int NumLenToPosStates = 4;
    private const int NumPosSlotBits = 6;
    private const uint StartPosModelIndex = 4;
    private const uint EndPosModelIndex = 14;
    private const uint NumFullDistances = 1u << ((int)EndPosModelIndex / 2);
    private const int NumAlignBits = 4;
    private const int NumBitModelTotalBits = 11;
    private const uint BitModelTotal = 1u << NumBitModelTotalBits;
    private const int NumMoveBits = 5;
    private const uint TopValue = 1u << 24;

    public static void DecompressRaw(Stream input, Stream output, long compressedSize, long uncompressedSize)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        long startPos = input.CanSeek ? input.Position : 0;
        Span<byte> properties = stackalloc byte[5];
        input.ReadExactly(properties);

        long remaining = compressedSize >= 0 ? compressedSize - 5 : -1;
        if (compressedSize >= 0 && remaining < 0)
        {
            throw new InvalidDataException($"LZMA compressed size {compressedSize} is shorter than the 5-byte properties header.");
        }

        DecodeCore(input, output, properties, remaining, uncompressedSize);

        if (compressedSize >= 0 && input.CanSeek)
        {
            input.Position = startPos + compressedSize;
        }
    }

    public static void DecompressStreamWithHeader(Stream input, Stream output, long compressedSize = -1)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        long startPos = input.CanSeek ? input.Position : 0;
        Span<byte> header = stackalloc byte[13];
        input.ReadExactly(header);

        ReadOnlySpan<byte> properties = header[..5];
        long outSize = BinaryPrimitives.ReadInt64LittleEndian(header[5..13]);

        long remaining = compressedSize >= 0 ? compressedSize - 13 : -1;
        if (compressedSize >= 0 && remaining < 0)
        {
            throw new InvalidDataException($"LZMA compressed size {compressedSize} is shorter than the 13-byte header.");
        }

        DecodeCore(input, output, properties, remaining, outSize);

        if (compressedSize >= 0 && input.CanSeek)
        {
            input.Position = startPos + compressedSize;
        }
    }

    private static void DecodeCore(
        Stream input,
        Stream output,
        ReadOnlySpan<byte> properties,
        long compressedLimit,
        long uncompressedSize)
    {
        int lc = properties[0] % 9;
        int remainder = properties[0] / 9;
        int lp = remainder % 5;
        int pb = remainder / 5;
        if (pb > NumPosStatesBitsMax)
        {
            throw new InvalidDataException($"Invalid LZMA pb property: {pb}.");
        }

        uint dicSize = BinaryPrimitives.ReadUInt32LittleEndian(properties[1..5]);
        if (dicSize > MaxDictionarySize)
        {
            throw new InvalidDataException($"LZMA dictionary size {dicSize} exceeds safety limit of {MaxDictionarySize} bytes.");
        }

        uint dicSizeCheck = Math.Max(dicSize, 1u);
        uint windowSize = Math.Max(dicSizeCheck, 4096u);
        uint posStateMask = (1u << pb) - 1u;
        uint numPosStates = 1u << pb;

        var outWindow = new OutWindow(output, windowSize);
        var rangeDecoder = new RangeDecoder(input, compressedLimit);

        ushort[] isMatchDecoders = CreateProbs(NumStates << NumPosStatesBitsMax);
        ushort[] isRepDecoders = CreateProbs(NumStates);
        ushort[] isRepG0Decoders = CreateProbs(NumStates);
        ushort[] isRepG1Decoders = CreateProbs(NumStates);
        ushort[] isRepG2Decoders = CreateProbs(NumStates);
        ushort[] isRep0LongDecoders = CreateProbs(NumStates << NumPosStatesBitsMax);

        var posSlotDecoders = new BitTreeDecoder[NumLenToPosStates];
        for (int i = 0; i < NumLenToPosStates; i++)
        {
            posSlotDecoders[i] = new BitTreeDecoder(NumPosSlotBits);
        }

        ushort[] posDecoders = CreateProbs(NumFullDistances - EndPosModelIndex);
        var posAlignDecoder = new BitTreeDecoder(NumAlignBits);

        var lenDecoder = new LenDecoder(numPosStates);
        var repLenDecoder = new LenDecoder(numPosStates);
        var literalDecoder = new LiteralDecoder(lp, lc);

        uint state = 0;
        uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
        ulong nowPos = 0;
        bool hasKnownOutSize = uncompressedSize >= 0;
        ulong outSize64 = hasKnownOutSize ? (ulong)uncompressedSize : 0;

        if (!hasKnownOutSize || nowPos < outSize64)
        {
            if (rangeDecoder.DecodeBit(ref isMatchDecoders[state << NumPosStatesBitsMax]) != 0)
            {
                throw new InvalidDataException("Invalid LZMA stream: first symbol must be a literal.");
            }
            state = UpdateChar(state);
            byte b = literalDecoder.DecodeNormal(rangeDecoder, 0, 0);
            outWindow.PutByte(b);
            nowPos++;
        }

        while (!hasKnownOutSize || nowPos < outSize64)
        {
            uint posState = (uint)nowPos & posStateMask;
            uint matchIndex = (state << NumPosStatesBitsMax) + posState;
            if (rangeDecoder.DecodeBit(ref isMatchDecoders[matchIndex]) == 0)
            {
                byte prevByte = outWindow.GetByte(0);
                byte b = state >= 7
                    ? literalDecoder.DecodeWithMatchByte(rangeDecoder, (uint)nowPos, prevByte, outWindow.GetByte(rep0))
                    : literalDecoder.DecodeNormal(rangeDecoder, (uint)nowPos, prevByte);
                outWindow.PutByte(b);
                state = UpdateChar(state);
                nowPos++;
            }
            else
            {
                uint len;
                if (rangeDecoder.DecodeBit(ref isRepDecoders[state]) == 1)
                {
                    if (rangeDecoder.DecodeBit(ref isRepG0Decoders[state]) == 0)
                    {
                        if (rangeDecoder.DecodeBit(ref isRep0LongDecoders[matchIndex]) == 0)
                        {
                            state = UpdateShortRep(state);
                            outWindow.PutByte(outWindow.GetByte(rep0));
                            nowPos++;
                            continue;
                        }
                    }
                    else
                    {
                        uint distance;
                        if (rangeDecoder.DecodeBit(ref isRepG1Decoders[state]) == 0)
                        {
                            distance = rep1;
                        }
                        else
                        {
                            if (rangeDecoder.DecodeBit(ref isRepG2Decoders[state]) == 0)
                            {
                                distance = rep2;
                            }
                            else
                            {
                                distance = rep3;
                                rep3 = rep2;
                            }
                            rep2 = rep1;
                        }
                        rep1 = rep0;
                        rep0 = distance;
                    }

                    len = repLenDecoder.Decode(rangeDecoder, posState) + MatchMinLen;
                    state = UpdateRep(state);
                }
                else
                {
                    rep3 = rep2;
                    rep2 = rep1;
                    rep1 = rep0;
                    len = MatchMinLen + lenDecoder.Decode(rangeDecoder, posState);
                    state = UpdateMatch(state);

                    uint lenToPosState = GetLenToPosState(len);
                    uint posSlot = posSlotDecoders[lenToPosState].Decode(rangeDecoder);
                    if (posSlot >= StartPosModelIndex)
                    {
                        int numDirectBits = (int)((posSlot >> 1) - 1);
                        rep0 = (2u | (posSlot & 1u)) << numDirectBits;
                        if (posSlot < EndPosModelIndex)
                        {
                            // Keep startIndex signed: when posSlot == 4, startIndex is -1 and m starts at 1.
                            int startIndex = (int)rep0 - (int)posSlot - 1;
                            rep0 += BitTreeDecoder.ReverseDecode(posDecoders, startIndex, rangeDecoder, numDirectBits);
                        }
                        else
                        {
                            rep0 += rangeDecoder.DecodeDirectBits(numDirectBits - NumAlignBits) << NumAlignBits;
                            rep0 += posAlignDecoder.ReverseDecode(rangeDecoder);
                        }
                    }
                    else
                    {
                        rep0 = posSlot;
                    }
                }

                if (rep0 >= nowPos || rep0 >= dicSizeCheck)
                {
                    if (rep0 == uint.MaxValue)
                    {
                        break;
                    }
                    throw new InvalidDataException($"Invalid LZMA match distance {rep0} at output position {nowPos}.");
                }

                if (hasKnownOutSize && nowPos + len > outSize64)
                {
                    throw new InvalidDataException($"LZMA match length {len} exceeds expected output size {outSize64} at position {nowPos}.");
                }

                outWindow.CopyBlock(rep0, len);
                nowPos += len;
            }
        }

        outWindow.Flush();

        if (hasKnownOutSize && nowPos != outSize64)
        {
            throw new InvalidDataException($"LZMA output size mismatch: decoded {nowPos} bytes, expected {outSize64} bytes.");
        }
    }

    private static ushort[] CreateProbs(uint count)
    {
        var probs = new ushort[count];
        probs.AsSpan().Fill((ushort)(BitModelTotal >> 1));
        return probs;
    }

    private static uint UpdateChar(uint index)
    {
        if (index < 4) return 0;
        if (index < 10) return index - 3;
        return index - 6;
    }

    private static uint UpdateMatch(uint index) => index < 7 ? 7u : 10u;

    private static uint UpdateRep(uint index) => index < 7 ? 8u : 11u;

    private static uint UpdateShortRep(uint index) => index < 7 ? 9u : 11u;

    private static uint GetLenToPosState(uint len)
    {
        uint adjusted = len - MatchMinLen;
        return adjusted < NumLenToPosStates ? adjusted : NumLenToPosStates - 1;
    }

    private sealed class OutWindow
    {
        private readonly Stream _output;
        private readonly byte[] _buffer;
        private readonly uint _windowSize;
        private uint _pos;
        private uint _streamPos;

        public OutWindow(Stream output, uint windowSize)
        {
            _output = output;
            _windowSize = windowSize;
            _buffer = new byte[windowSize];
        }

        public void PutByte(byte b)
        {
            _buffer[_pos++] = b;
            if (_pos >= _windowSize)
            {
                Flush();
            }
        }

        public byte GetByte(uint distance)
        {
            uint pos = unchecked(_pos - distance - 1u);
            if (pos >= _windowSize)
            {
                pos += _windowSize;
            }
            return _buffer[pos];
        }

        public void CopyBlock(uint distance, uint len)
        {
            uint pos = unchecked(_pos - distance - 1u);
            if (pos >= _windowSize)
            {
                pos += _windowSize;
            }

            for (; len > 0; len--)
            {
                if (pos >= _windowSize)
                {
                    pos = 0;
                }
                _buffer[_pos++] = _buffer[pos++];
                if (_pos >= _windowSize)
                {
                    Flush();
                }
            }
        }

        public void Flush()
        {
            uint size = _pos - _streamPos;
            if (size == 0)
            {
                return;
            }
            _output.Write(_buffer, (int)_streamPos, (int)size);
            if (_pos >= _windowSize)
            {
                _pos = 0;
            }
            _streamPos = _pos;
        }
    }

    private sealed class RangeDecoder
    {
        private readonly Stream _input;
        private readonly byte[] _buffer = new byte[65536];
        private int _bufferPos;
        private int _bufferLen;
        private long _remaining;
        private uint _range = uint.MaxValue;
        private uint _code;

        public RangeDecoder(Stream input, long compressedLimit)
        {
            _input = input;
            _remaining = compressedLimit;
            for (int i = 0; i < 5; i++)
            {
                int b = ReadRawByte();
                if (b < 0)
                {
                    throw new InvalidDataException("Truncated LZMA range coder header.");
                }
                _code = (_code << 8) | (uint)b;
            }
        }

        private int ReadRawByte()
        {
            if (_bufferPos >= _bufferLen)
            {
                if (_remaining == 0)
                {
                    return -1;
                }
                int toRead = _remaining > 0 ? (int)Math.Min(_buffer.Length, _remaining) : _buffer.Length;
                _bufferLen = _input.Read(_buffer, 0, toRead);
                _bufferPos = 0;
                if (_bufferLen <= 0)
                {
                    return -1;
                }
                if (_remaining > 0)
                {
                    _remaining -= _bufferLen;
                }
            }
            return _buffer[_bufferPos++];
        }

        private byte ReadByteOrZero()
        {
            int b = ReadRawByte();
            return b < 0 ? (byte)0 : (byte)b;
        }

        public uint DecodeDirectBits(int numTotalBits)
        {
            uint range = _range;
            uint code = _code;
            uint result = 0;
            for (int i = numTotalBits; i > 0; i--)
            {
                range >>= 1;
                uint t = (code - range) >> 31;
                code -= range & (t - 1u);
                result = (result << 1) | (1u - t);

                if (range < TopValue)
                {
                    code = (code << 8) | ReadByteOrZero();
                    range <<= 8;
                }
            }
            _range = range;
            _code = code;
            return result;
        }

        public uint DecodeBit(ref ushort prob)
        {
            uint newBound = (_range >> NumBitModelTotalBits) * prob;
            if (_code < newBound)
            {
                _range = newBound;
                prob = (ushort)(prob + ((BitModelTotal - prob) >> NumMoveBits));
                if (_range < TopValue)
                {
                    _code = (_code << 8) | ReadByteOrZero();
                    _range <<= 8;
                }
                return 0;
            }
            else
            {
                _range -= newBound;
                _code -= newBound;
                prob = (ushort)(prob - (prob >> NumMoveBits));
                if (_range < TopValue)
                {
                    _code = (_code << 8) | ReadByteOrZero();
                    _range <<= 8;
                }
                return 1;
            }
        }
    }

    private sealed class BitTreeDecoder
    {
        private readonly ushort[] _models;
        private readonly int _numBitLevels;

        public BitTreeDecoder(int numBitLevels)
        {
            _numBitLevels = numBitLevels;
            _models = CreateProbs(1u << numBitLevels);
        }

        public uint Decode(RangeDecoder rangeDecoder)
        {
            uint m = 1;
            for (int i = _numBitLevels; i > 0; i--)
            {
                m = (m << 1) + rangeDecoder.DecodeBit(ref _models[m]);
            }
            return m - (1u << _numBitLevels);
        }

        public uint ReverseDecode(RangeDecoder rangeDecoder) =>
            ReverseDecode(_models, 0, rangeDecoder, _numBitLevels);

        public static uint ReverseDecode(ushort[] models, int startIndex, RangeDecoder rangeDecoder, int numBitLevels)
        {
            int m = 1;
            uint symbol = 0;
            for (int i = 0; i < numBitLevels; i++)
            {
                uint bit = rangeDecoder.DecodeBit(ref models[startIndex + m]);
                m <<= 1;
                m += (int)bit;
                symbol |= bit << i;
            }
            return symbol;
        }
    }

    private sealed class LenDecoder
    {
        private ushort _choice = (ushort)(BitModelTotal >> 1);
        private ushort _choice2 = (ushort)(BitModelTotal >> 1);
        private readonly BitTreeDecoder[] _lowCoders;
        private readonly BitTreeDecoder[] _midCoders;
        private readonly BitTreeDecoder _highCoder = new(NumHighLenBits);

        public LenDecoder(uint numPosStates)
        {
            _lowCoders = new BitTreeDecoder[numPosStates];
            _midCoders = new BitTreeDecoder[numPosStates];
            for (uint i = 0; i < numPosStates; i++)
            {
                _lowCoders[i] = new BitTreeDecoder(NumLowLenBits);
                _midCoders[i] = new BitTreeDecoder(NumMidLenBits);
            }
        }

        public uint Decode(RangeDecoder rangeDecoder, uint posState)
        {
            if (rangeDecoder.DecodeBit(ref _choice) == 0)
            {
                return _lowCoders[posState].Decode(rangeDecoder);
            }

            uint symbol = NumLowLenSymbols;
            if (rangeDecoder.DecodeBit(ref _choice2) == 0)
            {
                symbol += _midCoders[posState].Decode(rangeDecoder);
            }
            else
            {
                symbol += NumMidLenSymbols;
                symbol += _highCoder.Decode(rangeDecoder);
            }
            return symbol;
        }
    }

    private sealed class LiteralDecoder
    {
        private readonly ushort[][] _coders;
        private readonly int _numPrevBits;
        private readonly uint _posMask;

        public LiteralDecoder(int numPosBits, int numPrevBits)
        {
            _numPrevBits = numPrevBits;
            _posMask = (1u << numPosBits) - 1u;
            uint numStates = 1u << (numPrevBits + numPosBits);
            _coders = new ushort[numStates][];
            for (uint i = 0; i < numStates; i++)
            {
                _coders[i] = CreateProbs(0x300);
            }
        }

        private ushort[] GetCoder(uint pos, byte prevByte)
        {
            uint state = ((pos & _posMask) << _numPrevBits) + (uint)(prevByte >> (8 - _numPrevBits));
            return _coders[state];
        }

        public byte DecodeNormal(RangeDecoder rangeDecoder, uint pos, byte prevByte)
        {
            ushort[] decoders = GetCoder(pos, prevByte);
            uint symbol = 1;
            do
            {
                symbol = (symbol << 1) | rangeDecoder.DecodeBit(ref decoders[symbol]);
            } while (symbol < 0x100);
            return (byte)symbol;
        }

        public byte DecodeWithMatchByte(RangeDecoder rangeDecoder, uint pos, byte prevByte, byte matchByte)
        {
            ushort[] decoders = GetCoder(pos, prevByte);
            uint symbol = 1;
            do
            {
                uint matchBit = (uint)(matchByte >> 7) & 1u;
                matchByte <<= 1;
                uint bit = rangeDecoder.DecodeBit(ref decoders[((1u + matchBit) << 8) + symbol]);
                symbol = (symbol << 1) | bit;
                if (matchBit != bit)
                {
                    while (symbol < 0x100)
                    {
                        symbol = (symbol << 1) | rangeDecoder.DecodeBit(ref decoders[symbol]);
                    }
                    break;
                }
            } while (symbol < 0x100);
            return (byte)symbol;
        }
    }
}

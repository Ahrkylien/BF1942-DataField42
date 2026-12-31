# Bf1942ServerQuery: multi-packet replies

**File:** `BF1942.Core/ServerQuery/Bf1942ServerQuery.cs`

## 1. Complete replies are discarded when packets duplicate or arrive out of order

```csharp
if (properties.ContainsKey("final"))
{
    receivedFinalPacket = true;
    expectedNumberOfPackets = uint.Parse(properties["queryid"].Split('.')[1]);
}

if (receivedFinalPacket && i + 1 == expectedNumberOfPackets)
    break;
```

`properties` is shared between packets, so once any packet carries `final` the check stays true and
`expectedNumberOfPackets` is re-read from whichever packet arrived last. The break also compares `i + 1`,
the number of receives, instead of which packets are actually held. A duplicate or a reordered packet
therefore never satisfies it, and a reply that arrived in full is thrown away.

Fix: parse each datagram into its own dictionary before merging, take the count only from the packet that
carries `final`, and keep the arrived packet numbers in a `HashSet<uint>`. Done when its count equals the
expected number. The same bug was fixed in the python master server.

## 2. An incomplete reply is returned as if it were complete

When the loop runs out after 20 reads it falls through to `return new Bf1942QueryResult(properties)`, so a
truncated playerlist or a half filled property set reaches the caller with no error. It should fail instead,
the way a timeout does.

## 3. The parse loop can read past the end of the array

```csharp
for (int j = 0; j < dataList.Length / 2; j++)
    properties[dataList[j * 2 + 1]] = dataList[j * 2 + 2];
```

With an even `Length` the last iteration reads index `Length` and throws `IndexOutOfRangeException`, which is
not caught since only `OperationCanceledException` is handled. An even split happens on a trailing backslash
or an unpaired key: `"\a\1\"` splits into 4 elements.

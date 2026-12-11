using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class PatchSizeTests
{
    [TestMethod]
    public void LargeEqualPropertiesInDifferentObjectsUseSmallerMoves()
    {
        string value = JsonSerializer.Serialize(new { payload = new string('x', 1024), metadata = new { version = 1 } });
        string original = $$$"""{"left":{"old":{{{value}}},"keep":true},"right":{"keep":true}}""";
        string modified = $$$"""{"left":{"keep":true},"right":{"keep":true,"new":{{{value}}}}}""";

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual(1, operations.Count, patch);
            Assert.AreEqual("mv", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/left/old", operations[0]!["f"]!.GetValue<string>());
            Assert.AreEqual("/right/new", operations[0]!["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified),
                JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));

            var addAndRemove = new JsonArray(
                new JsonObject { ["op"] = "a", ["p"] = "/right/new", ["v"] = JsonNode.Parse(value) },
                new JsonObject { ["op"] = "rm", ["p"] = "/left/old" });
            string expanded = addAndRemove.ToJsonString(indented ? new JsonSerializerOptions { WriteIndented = true } : null);
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(expanded), Encoding.UTF8.GetByteCount(patch));
        }
    }

    [TestMethod]
    public void NestedStableSourcesCanBeCopiedAcrossSiblingEdits()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["box/~"] = new { source = text, sibling = 0 },
            ["keep"] = true
        });
        JsonObject modified = JsonNode.Parse(original)!.AsObject();
        modified["box/~"]!["sibling"] = 1;
        modified["copy"] = text;
        modified["second"] = text;

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified.ToJsonString(), indented);
            JsonObject[] copies = PatchTestHelpers.ParseOperations(patch).AsArray().Select(node => node!.AsObject())
                .Where(op => op["op"]!.GetValue<string>() == "cp").ToArray();
            Assert.HasCount(2, copies);
            Assert.IsTrue(copies.All(op => op["f"]!.GetValue<string>() == "/box~1~0/source"));
            var options = new JsonSerializerOptions { WriteIndented = indented };
            foreach (JsonObject copy in copies)
            {
                var add = new JsonArray(new JsonObject { ["op"] = "a", ["p"] = copy["p"]!.GetValue<string>(), ["v"] = text });
                Assert.IsLessThan(Encoding.UTF8.GetByteCount(add.ToJsonString(options)),
                    Encoding.UTF8.GetByteCount(new JsonArray(copy.DeepClone()).ToJsonString(options)));
            }
            Assert.IsTrue(JsonNode.DeepEquals(modified, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void NestedArraySourcesAreNotCopiedWhenTheirIndicesChange()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { box = new { items = new[] { text, "small" } }, keep = true });
        string stable = JsonSerializer.Serialize(new { box = new { items = new[] { text, "small" } }, keep = true, copy = text });
        string shifted = JsonSerializer.Serialize(new { box = new { items = new[] { "new", text, "small" } }, keep = true, copy = text });
        foreach (bool indented in new[] { false, true })
        {
            string stablePatch = JsonMorph.GeneratePatch(original, stable, indented);
            Assert.IsTrue(PatchTestHelpers.ParseOperations(stablePatch).AsArray().Any(op =>
                op!["op"]!.GetValue<string>() == "cp" && op["f"]!.GetValue<string>() == "/box/items/0"));
            string shiftedPatch = JsonMorph.GeneratePatch(original, shifted, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(shiftedPatch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(shifted), JsonNode.Parse(JsonMorph.ApplyPatch(original, shiftedPatch))));
        }
    }

    [TestMethod]
    public void ChangedNestedSourceCanBeCopiedBeforeItsEdit()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { box = new { source = text, nil = (string?)null }, keep = true });
        string changed = JsonSerializer.Serialize(new { box = new { source = "changed", nil = (string?)null }, keep = true, copy = text });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, changed, indented);
            Assert.IsTrue(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp" && op["f"]!.GetValue<string>() == "/box/source"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(changed), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void NestedCopiesDoNotUseAmbiguousNamesOrLongerPaths()
    {
        string text = new('x', 150);
        string longName = new('p', 300);
        string original = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["box"] = new Dictionary<string, object?> { [""] = text, [longName] = text },
            ["keep"] = true
        });
        JsonObject modified = JsonNode.Parse(original)!.AsObject();
        modified["copy"] = text;
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified.ToJsonString(), indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(JsonNode.DeepEquals(modified, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void DuplicateNestedNamesRetainExistingGenerationFailure()
    {
        string value = JsonSerializer.Serialize(new string('x', 500));
        string original = $$"""{"box":{"source":{{value}},"source":{{value}}},"keep":true}""";
        string modified = $$"""{"box":{"source":{{value}},"source":{{value}}},"keep":true,"copy":{{value}}}""";
        foreach (bool indented in new[] { false, true })
        {
            Assert.ThrowsExactly<ArgumentException>(() => JsonMorph.GeneratePatch(original, modified, indented));
        }
    }

    [TestMethod]
    public void NestedSourceCanBeCopiedBeforeAncestorReplacement()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { box = new { source = text, sibling = 0 }, keep = true });
        string modified = JsonSerializer.Serialize(new { box = 1, keep = true, copy = text });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsTrue(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp" && op["f"]!.GetValue<string>() == "/box/source"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void MovedAncestorIsNotUsedAsNestedCopySource()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { box = new { source = text }, keep = true });
        string modified = JsonSerializer.Serialize(new { renamed = new { source = text }, keep = true, copy = text });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.IsTrue(operations.Any(op => op!["op"]!.GetValue<string>() == "mv" && op["f"]!.GetValue<string>() == "/box"));
            Assert.IsFalse(operations.Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void WholeArraySubtreesCanMoveWithoutChangingTheirContents()
    {
        string value = JsonSerializer.Serialize(Enumerable.Range(0, 80).Select(index => $"item-{index:D3}").ToArray());
        JsonObject originalNode = new()
        {
            ["left"] = new JsonObject { ["payload"] = JsonNode.Parse(value), ["keep"] = new string('k', 512) },
            ["right"] = new JsonObject { ["keep"] = true }
        };
        JsonObject modifiedNode = originalNode.DeepClone().AsObject();
        modifiedNode["left"]!.AsObject().Remove("payload");
        modifiedNode["right"]!["payload"] = JsonNode.Parse(value);
        string original = originalNode.ToJsonString();
        string modified = modifiedNode.ToJsonString();

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual("mv", operations[0]!["op"]!.GetValue<string>(), patch);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified),
                JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void NewTopLevelValuesCanBeCopiedAfterInsertion()
    {
        string text = new('x', 500);
        string original = "{}";
        string modified = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["new/~source"] = new { text, numbers = new[] { 1, 2 } },
            ["second"] = new { text, numbers = new[] { 1, 2 } },
            ["third"] = new { text, numbers = new[] { 1, 2 } }
        });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual("a", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/new~1~0source", operations[0]!["p"]!.GetValue<string>());
            Assert.IsTrue(operations.Skip(1).All(op => op!["op"]!.GetValue<string>() == "cp" &&
                op["f"]!.GetValue<string>() == "/new~1~0source"));
            Assert.HasCount(3, operations);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void CrossObjectMoveEscapesSourceAndDestinationPropertyNames()
    {
        string value = JsonSerializer.Serialize(new { payload = new string('x', 512) });
        string original = $$$"""{"left":{"old/~":{{{value}}},"keep":true},"right":{"keep":true}}""";
        string modified = $$$"""{"left":{"keep":true},"right":{"keep":true,"new/~":{{{value}}}}}""";

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonObject move = PatchTestHelpers.ParseOperations(patch)[0]!.AsObject();
            Assert.AreEqual("mv", move["op"]!.GetValue<string>());
            Assert.AreEqual("/left/old~1~0", move["f"]!.GetValue<string>());
            Assert.AreEqual("/right/new~1~0", move["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified),
                JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void NestedSearchStopsForOversizedDocuments()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { box = new { source = text, padding = new string('y', 66000) }, keep = true });
        string modified = JsonSerializer.Serialize(new { box = new { source = text, padding = new string('y', 66000) }, keep = true, copy = text });
        string patch = JsonMorph.GeneratePatch(original, modified, false);
        Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
    }

    [TestMethod]
    public void RepeatedArrayInsertionsDoNotUseUnstableArrayIndices()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { items = Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}") });
        string modified = JsonSerializer.Serialize(new { items = new[] { text, text }.Concat(
            Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}")) });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void CrossObjectMoveRetainsDestinationInsertionOrder()
    {
        string value = JsonSerializer.Serialize(new { payload = new string('x', 512) });
        string original = $$$"""{"left":{"old":{{{value}}},"keep":"{{{new string('k', 512)}}}"},"right":{"keep":true}}""";
        string modified = $$$"""{"left":{"keep":"{{{new string('k', 512)}}}"},"right":{"keep":true,"first":1,"new":{{{value}}},"last":2}}""";
        var historicalOperations = new JsonArray(
            new JsonObject { ["op"] = "rm", ["p"] = "/left/old" },
            new JsonObject { ["op"] = "a", ["p"] = "/right/first", ["v"] = 1 },
            new JsonObject { ["op"] = "a", ["p"] = "/right/new", ["v"] = JsonNode.Parse(value) },
            new JsonObject { ["op"] = "a", ["p"] = "/right/last", ["v"] = 2 });
        string baselineResult = JsonMorph.ApplyPatch(original, historicalOperations.ToJsonString(), false);
        Assert.AreEqual(modified, baselineResult);

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.AreEqual(baselineResult, JsonMorph.ApplyPatch(original, patch, false));
        }
    }

    [TestMethod]
    public void NewSourcePrecedesCopiesIntoShiftingArrayIndices()
    {
        string text = new('x', 500);
        string[] oldItems = Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = oldItems });
        string modified = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["new/~source"] = text,
            ["items"] = new[] { text, text }.Concat(oldItems).ToArray()
        });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual("a", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/new~1~0source", operations[0]!["p"]!.GetValue<string>());
            JsonNode?[] copies = operations.Where(op => op!["op"]!.GetValue<string>() == "cp").ToArray();
            Assert.HasCount(2, copies);
            Assert.AreEqual("/items/0", copies[0]!["p"]!.GetValue<string>());
            Assert.AreEqual("/items/1", copies[1]!["p"]!.GetValue<string>());
            Assert.IsTrue(copies.All(op => op!["f"]!.GetValue<string>() == "/new~1~0source"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    [DataRow("""{"left":{"old":1},"right":{}}""", """{"left":{},"right":{"new":1}}""")]
    [DataRow("""{"left":{"old-a":{"value":"same"},"old-b":{"value":"same"}},"right":{}}""",
        """{"left":{},"right":{"new-a":{"value":"same"},"new-b":{"value":"same"}}}""")]
    [DataRow("""{"left":{"items":[{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}]},"right":{}}""",
        """{"left":{"items":[]},"right":{"moved":{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}}}""")]
    [DataRow("""{"left":{"old":{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}},"right":{"new":{"keep":true}}}""",
        """{"left":{},"right":{"new":{"payload":"large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large-large"}}}""")]
    public void CrossObjectMoveCandidatesKeepAmbiguousAndUnsafeChangesUnmodified(string original, string modified)
    {
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray()
                .Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified),
                JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void LaterSourceAndOverLimitPatchesDoNotProduceNewSourceCopies()
    {
        string text = new('x', 500);
        string[] oldItems = Enumerable.Range(0, 8).Select(i => $"old-{i}-{new string('z', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = oldItems });
        string laterSource = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["items"] = new[] { text, text }.Concat(oldItems).ToArray(),
            ["source"] = text
        });
        string manyProperties = JsonSerializer.Serialize(Enumerable.Range(0, 9)
            .ToDictionary(i => $"new-{i}", _ => text));
        foreach (bool indented in new[] { false, true })
        foreach ((string before, string after) in new[] { (original, laterSource), ("{}", manyProperties) })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(JsonMorph.ApplyPatch(before, patch))));
        }
    }

    [TestMethod]
    public void StableSourceCopiesLargeValuesWithEscapedPathsAndPriorEdits()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["a/~source"] = new { text, data = new object?[] { null, 2 } },
            ["before"] = 0,
            ["items"] = new[] { 1, 2 }
        });
        JsonObject modified = JsonNode.Parse(original)!.AsObject();
        modified["before"] = 1;
        modified["items"]!.AsArray().Insert(0, modified["a/~source"]!.DeepClone());
        modified["copy"] = modified["a/~source"]!.DeepClone();

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified.ToJsonString(), indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            JsonObject[] copies = operations.Select(node => node!.AsObject())
                .Where(op => op["op"]!.GetValue<string>() == "cp").ToArray();
            Assert.HasCount(2, copies);
            Assert.IsTrue(copies.All(op => op["f"]!.GetValue<string>() == "/a~1~0source"));
            Assert.IsTrue(JsonNode.DeepEquals(modified, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void ModifiedSourceCanBeCopiedBeforeArrayReplacement()
    {
        string text = new('x', 500);
        string original = JsonSerializer.Serialize(new { source = text, items = new[] { "old" } });
        string modified = JsonSerializer.Serialize(new { source = "changed", items = new[] { text }, copy = text });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsTrue(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp" && op["f"]!.GetValue<string>() == "/source"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void SeparatedTextEditsUseSmallerExistingOperationsInReverseOrder()
    {
        string shared = string.Concat(Enumerable.Range(0, 256).Select(i => $"segment-{i:D3}-😀-\\-\";"));
        string before = "prefix-A-" + shared + "-suffix-B";
        string after = "prefix-CHANGED-" + shared + "-suffix-UPDATED";
        string original = JsonSerializer.Serialize(before);
        string modified = JsonSerializer.Serialize(after);

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            if (operations.Count == 2)
            {
                Assert.IsTrue(operations.All(op => op!["op"]!.GetValue<string>() == "td"));
                Assert.IsGreaterThan(operations[1]!["v"]!["s"]!.GetValue<int>(), operations[0]!["v"]!["s"]!.GetValue<int>());
            }
            else
                Assert.AreEqual("h5", operations.Single()!["op"]!.GetValue<string>());
            Assert.AreEqual(after, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))!.GetValue<string>());

            var replacement = new JsonArray(new JsonObject { ["op"] = "rp", ["p"] = "", ["v"] = after });
            var singleDiff = new JsonArray(new JsonObject
            {
                ["op"] = "td", ["p"] = "", ["v"] = new JsonObject { ["s"] = 7, ["dl"] = before.Length - 7, ["it"] = after[7..] }
            });
            var options = new JsonSerializerOptions { WriteIndented = indented };
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(replacement.ToJsonString(options)), Encoding.UTF8.GetByteCount(patch));
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(singleDiff.ToJsonString(options)), Encoding.UTF8.GetByteCount(patch));
        }
    }

    [TestMethod]
    public void MultipleSeparatedEditsUseSmallerSurrogateSafeDiffs()
    {
        string[] regions = Enumerable.Range(0, 3)
            .Select(region => string.Concat(Enumerable.Range(0, 120).Select(i => $"r{region}-{i:D3}-😀-\\-\";"))).ToArray();
        string before = "old-😀" + regions[0] + "remove-this" + regions[1] + "old-middle" + regions[2] + "old-end";
        string after = "new-😁-long" + regions[0] + regions[1] + "new" + regions[2] + "new-end";

        foreach ((string from, string to) in new[] { (before, after), (after, before) })
        foreach (bool indented in new[] { false, true })
        {
            string original = JsonSerializer.Serialize(from);
            string modified = JsonSerializer.Serialize(to);
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            string current = original;
            int previousStart = int.MaxValue;
            foreach (JsonNode? operation in operations)
            {
                if (operation!["op"]!.GetValue<string>() == "h5")
                {
                    current = JsonMorph.ApplyPatch(current, new JsonArray(operation.DeepClone()).ToJsonString(), false);
                    continue;
                }
                Assert.AreEqual("td", operation!["op"]!.GetValue<string>());
                string text = JsonNode.Parse(current)!.GetValue<string>();
                int start = operation["v"]!["s"]!.GetValue<int>();
                int end = start + operation["v"]!["dl"]!.GetValue<int>();
                Assert.IsLessThan(previousStart, start);
                Assert.IsFalse(start > 0 && start < text.Length && char.IsHighSurrogate(text[start - 1]) && char.IsLowSurrogate(text[start]));
                Assert.IsFalse(end > 0 && end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]));
                current = JsonMorph.ApplyPatch(current, new JsonArray(operation.DeepClone()).ToJsonString(), false);
                previousStart = start;
            }
            Assert.AreEqual(to, JsonNode.Parse(current)!.GetValue<string>());

            var options = new JsonSerializerOptions { WriteIndented = indented };
            var replace = new JsonArray(new JsonObject { ["op"] = "rp", ["p"] = "", ["v"] = to });
            var single = new JsonArray(new JsonObject
            {
                ["op"] = "td", ["p"] = "", ["v"] = new JsonObject { ["s"] = 0, ["dl"] = from.Length, ["it"] = to }
            });
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(replace.ToJsonString(options)), Encoding.UTF8.GetByteCount(patch));
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(single.ToJsonString(options)), Encoding.UTF8.GetByteCount(patch));
        }
    }

    [TestMethod]
    public void NullIsNotUsedAsCopySource()
    {
        const string original = """{"source":null,"other":0}""";
        const string modified = """{"source":null,"other":1}""";
        string patch = JsonMorph.GeneratePatch(original, modified, false);
        Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(op => op!["op"]!.GetValue<string>() == "cp"));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
    }

    [TestMethod]
    public void SplitTextEditsRoundTripSurrogatesEscapesAndVaryingLengths()
    {
        string[] middles =
        [
            string.Concat(Enumerable.Repeat("😀\\\"abc", 100)),
            new string('x', 1000),
            string.Concat(Enumerable.Range(0, 100).Select(i => $"{i:D3}🙂"))
        ];
        foreach (string middle in middles)
        foreach ((string leftBefore, string leftAfter, string rightBefore, string rightAfter) in new[]
        {
            ("😀old", "😁a longer left", "😀old", "😁"),
            ("a", "longer", "remove me", ""),
            ("longer", "", "x", "inserted")
        })
        foreach (bool indented in new[] { false, true })
        {
            string original = JsonSerializer.Serialize(new Dictionary<string, string> { ["a/b~c"] = leftBefore + middle + rightBefore });
            string modified = JsonSerializer.Serialize(new Dictionary<string, string> { ["a/b~c"] = leftAfter + middle + rightAfter });
            foreach ((string from, string to) in new[] { (original, modified), (modified, original) })
            {
                string patch = JsonMorph.GeneratePatch(from, to, indented);
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(to), JsonNode.Parse(JsonMorph.ApplyPatch(from, patch))));
                foreach (JsonNode? operation in PatchTestHelpers.ParseOperations(patch).AsArray().Where(o => o!["op"]!.GetValue<string>() == "td"))
                {
                    string current = JsonNode.Parse(from)!["a/b~c"]!.GetValue<string>();
                    int start = operation!["v"]!["s"]!.GetValue<int>();
                    int end = start + operation["v"]!["dl"]!.GetValue<int>();
                    Assert.IsFalse(start > 0 && start < current.Length && char.IsHighSurrogate(current[start - 1]) && char.IsLowSurrogate(current[start]));
                    Assert.IsFalse(end > 0 && end < current.Length && char.IsHighSurrogate(current[end - 1]) && char.IsLowSurrogate(current[end]));
                }
            }
        }
    }

    [TestMethod]
    public void ShortCommonInteriorAndOversizedRegionFallBack()
    {
        foreach ((string before, string after) in new[]
        {
            (new string('a', 8000) + new string('x', 64) + new string('c', 8000),
             new string('b', 8000) + new string('x', 64) + new string('d', 8000)),
            ("A" + new string('x', 20000) + "B", "C" + new string('x', 20000) + "D")
        })
        foreach (bool indented in new[] { false, true })
        {
            string original = JsonSerializer.Serialize(before);
            string modified = JsonSerializer.Serialize(after);
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.HasCount(1, PatchTestHelpers.ParseOperations(patch).AsArray());
            Assert.AreEqual(after, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))!.GetValue<string>());
        }
    }

    [TestMethod]
    public void ReplacingClearedArrayIsSmallerThanHistoricalPatch()
    {
        const string original = """{"Section":["slug1","slug2","slug3"],"Tag":["unchanged"]}""";
        const string modified = """{"Section":[],"Tag":["unchanged"]}""";
        const string historical = """[{"op":"rm","p":"/Section/0"},{"op":"rm","p":"/Section/0"},{"op":"rm","p":"/Section/0"}]""";

        foreach (bool indented in new[] { false, true })
        {
            string previousPatch = JsonNode.Parse(historical)!.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            int previousBytes = Encoding.UTF8.GetByteCount(previousPatch);
            int bytes = Encoding.UTF8.GetByteCount(patch);
            Console.WriteLine($"clear, indented={indented}: {previousBytes} -> {bytes} bytes");
            Assert.IsLessThan(previousBytes, bytes);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, previousPatch))));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
            Assert.ThrowsExactly<InvalidOperationException>(() => JsonMorph.ApplyPatch("""{"Section":["other"],"Tag":["unchanged"]}""", patch, original));
        }
    }

    [TestMethod]
    public void MiddleInsertionsAndRemovalsPreserveLongSuffix()
    {
        string[] values = Enumerable.Range(0, 6).Select(i => $"{i}-{new string('x', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = values });
        string modified = JsonSerializer.Serialize(new { items = values.Take(1).Concat(new[] { "new1", "new2" }).Concat(values.Skip(1)) });
        JsonArray historicalInsert =
        [
            new JsonObject { ["op"] = "rp", ["p"] = "/items/1", ["v"] = "new1" },
            new JsonObject { ["op"] = "rp", ["p"] = "/items/2", ["v"] = "new2" },
            TextDiff(3, "1"), TextDiff(4, "2"), TextDiff(5, "3"),
            new JsonObject { ["op"] = "a", ["p"] = "/items/6", ["v"] = values[4] },
            new JsonObject { ["op"] = "a", ["p"] = "/items/7", ["v"] = values[5] }
        ];
        JsonArray historicalRemoval =
        [
            new JsonObject { ["op"] = "rp", ["p"] = "/items/1", ["v"] = values[1] },
            new JsonObject { ["op"] = "rp", ["p"] = "/items/2", ["v"] = values[2] },
            TextDiff(3, "3"), TextDiff(4, "4"), TextDiff(5, "5"),
            new JsonObject { ["op"] = "rm", ["p"] = "/items/6" },
            new JsonObject { ["op"] = "rm", ["p"] = "/items/6" }
        ];

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            string oldPatch = historicalInsert.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            Console.WriteLine($"insert, indented={indented}: {Encoding.UTF8.GetByteCount(oldPatch)} -> {Encoding.UTF8.GetByteCount(patch)} bytes");
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(oldPatch), Encoding.UTF8.GetByteCount(patch));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, oldPatch))));
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.AreEqual(2, operations.Count);
            Assert.AreEqual("a", operations[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/items/1", operations[0]!["p"]!.GetValue<string>());
            Assert.AreEqual("/items/2", operations[1]!["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));

            string reverse = JsonMorph.GeneratePatch(modified, original, indented);
            string oldReverse = historicalRemoval.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            Console.WriteLine($"remove, indented={indented}: {Encoding.UTF8.GetByteCount(oldReverse)} -> {Encoding.UTF8.GetByteCount(reverse)} bytes");
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(oldReverse), Encoding.UTF8.GetByteCount(reverse));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(JsonMorph.ApplyPatch(modified, oldReverse))));
            JsonArray removals = JsonNode.Parse(reverse)!.AsArray();
            Assert.AreEqual(2, removals.Count);
            Assert.AreEqual("rm", removals[0]!["op"]!.GetValue<string>());
            Assert.AreEqual("/items/1", removals[0]!["p"]!.GetValue<string>());
            Assert.AreEqual("/items/1", removals[1]!["p"]!.GetValue<string>());
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(JsonMorph.ApplyPatch(modified, reverse))));
        }
    }

    private static JsonObject TextDiff(int index, string text) => new()
    {
        ["op"] = "td",
        ["p"] = $"/items/{index}",
        ["v"] = new JsonObject { ["s"] = 0, ["dl"] = 1, ["it"] = text }
    };

    [TestMethod]
    public void FormattingControlsActualSerializedChoice()
    {
        string[] values = Enumerable.Range(0, 4).Select(i => $"{i}-{new string('x', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = values });
        string modified = JsonSerializer.Serialize(new { items = new[] { values[2], values[3], values[0], values[1] } });

        string compact = JsonMorph.GeneratePatch(original, modified, false);
        string indented = JsonMorph.GeneratePatch(original, modified, true);
        Assert.AreEqual("ld", JsonNode.Parse(compact)![0]!["op"]!.GetValue<string>());
        Assert.AreEqual("mv", JsonNode.Parse(indented)![0]!["op"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, compact))));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, indented))));
    }

    [TestMethod]
    public void LargePropertyRenamesUseMovesAndRoundTrip()
    {
        string value = new string('x', 500);
        string original = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["container"] = new Dictionary<string, object>
            {
                ["old/~"] = value, ["other"] = value, ["old2"] = value, ["keep"] = true
            }
        });
        string modified = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["container"] = new Dictionary<string, object>
            {
                ["new/~"] = value, ["other"] = value, ["new2"] = value, ["keep"] = true
            }
        });

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            Assert.IsGreaterThanOrEqualTo(2, operations.Count);
            Assert.IsTrue(operations.Any(operation => operation!["f"]!.GetValue<string>() == "/container/old~1~0" &&
                operation["p"]!.GetValue<string>() == "/container/new~1~0"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
        }
    }

    [TestMethod]
    public void ModifiedPropertyRenamesUseMovesAndSmallerSubtreeEdits()
    {
        string payload = new string('x', 1024);
        string[] beforeValues =
        [
            JsonSerializer.Serialize(new { id = 1, payload, stable = true }),
            JsonSerializer.Serialize(Enumerable.Range(0, 12).Select(i => $"{i:D2}-{payload}").ToArray()),
            JsonSerializer.Serialize(payload)
        ];
        string[] afterValues =
        [
            JsonSerializer.Serialize(new { id = 2, payload, stable = true, added = "yes" }),
            JsonSerializer.Serialize(Enumerable.Range(0, 12).Select(i => i == 7 ? $"changed-{payload}" : $"{i:D2}-{payload}").ToArray()),
            JsonSerializer.Serialize(payload[..512] + "changed" + payload[519..])
        ];

        for (int i = 0; i < beforeValues.Length; i++)
        {
            string original = $$$"""{"box":{"old/~":{{{beforeValues[i]}}},"keep":true}}""";
            string modified = $$$"""{"box":{"new/~":{{{afterValues[i]}}},"keep":true}}""";
            string sourcePath = "/box/old~1~0";
            string destinationPath = "/box/new~1~0";
            var addRemove = new JsonArray(
                new JsonObject
                {
                    ["op"] = "a",
                    ["p"] = destinationPath,
                    ["v"] = JsonNode.Parse(afterValues[i])!.DeepClone()
                },
                new JsonObject { ["op"] = "rm", ["p"] = sourcePath });

            foreach (bool indented in new[] { false, true })
            {
                string patch = JsonMorph.GeneratePatch(original, modified, indented);
                JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
                Assert.AreEqual("mv", operations[0]!["op"]!.GetValue<string>());
                Assert.AreEqual(sourcePath, operations[0]!["f"]!.GetValue<string>());
                Assert.AreEqual(destinationPath, operations[0]!["p"]!.GetValue<string>());
                Assert.IsLessThan(
                    Encoding.UTF8.GetByteCount(addRemove.ToJsonString(new JsonSerializerOptions { WriteIndented = indented })),
                    Encoding.UTF8.GetByteCount(patch));
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified),
                    JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
            }
        }
    }

    [TestMethod]
    public void ModifiedRenameDoesNotGuessAmongMultipleOrUnrelatedValues()
    {
        string payload = new string('x', 512);
        string original = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["old-a"] = new { id = 1, payload },
            ["old-b"] = new { id = 2, payload }
        });
        string modified = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["new-a"] = new { id = 3, payload },
            ["new-b"] = new { id = 4, payload }
        });
        string unrelatedOriginal = JsonSerializer.Serialize(new { old = new string('a', 1024) });
        string unrelatedModified = JsonSerializer.Serialize(new { renamed = new string('b', 1024) });

        foreach ((string before, string after) in new[]
        {
            (original, modified),
            (unrelatedOriginal, unrelatedModified)
        })
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray()
                .Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after),
                JsonNode.Parse(JsonMorph.ApplyPatch(before, patch, before))));
        }
    }

    [TestMethod]
    public void ModifiedRenameRejectsDuplicateNestedPropertyNames()
    {
        const string original = """{"old":{"stable":true,"value":1,"value":2}}""";
        const string modified = """{"new":{"stable":true,"value":3}}""";
        string patch = JsonMorph.GeneratePatch(original, modified, writeIndented: false);

        JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
        Assert.IsFalse(operations.Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
        CollectionAssert.AreEquivalent(new[] { "a", "rm" }, operations
            .Select(operation => operation!["op"]!.GetValue<string>()).ToArray());
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(4)]
    public void ForwardBlockReorderUsesHistoricalMoveConventionsAndFewerBytes(int blockSize)
    {
        string[] values = Enumerable.Range(0, 20).Select(i => $"{i:D2}-{new string('x', 80)}").ToArray();
        string original = JsonSerializer.Serialize(new { items = values });
        string modified = JsonSerializer.Serialize(new { items = values.Skip(blockSize).Concat(values.Take(blockSize)) });
        var greedyMoves = new JsonArray();
        for (int i = 0; i < values.Length - blockSize; i++)
            greedyMoves.Add(new JsonObject { ["f"] = i + blockSize, ["t"] = i });
        var greedy = new JsonArray(new JsonObject
        {
            ["op"] = "ld",
            ["p"] = "/items",
            ["v"] = new JsonObject { ["m"] = greedyMoves }
        });

        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            string oldPatch = greedy.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(oldPatch), Encoding.UTF8.GetByteCount(patch));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, oldPatch))));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
            JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
            if (operations[0]!["op"]!.GetValue<string>() == "ld")
            {
                int target = values.Length;
                foreach (JsonNode? move in operations[0]!["v"]!["m"]!.AsArray())
                    Assert.AreEqual(target--, move!["t"]!.GetValue<int>());
            }
            else
            {
                Assert.AreEqual("mv", operations[0]!["op"]!.GetValue<string>());
                Assert.AreEqual($"/items/{values.Length - 1}", operations[0]!["p"]!.GetValue<string>());
            }
        }
    }

    [TestMethod]
    [DataRow("""{"old":[1,2],"destination":[3],"keep":true}""", """{"destination":[1,2],"keep":true}""")]
    [DataRow("""{"old":null,"keep":true}""", """{"new":null,"keep":true}""")]
    [DataRow("""{"":"value","keep":true}""", """{"new":"value","keep":true}""")]
    [DataRow("""{"old":"value","keep":true}""", """{"":"value","keep":true}""")]
    [DataRow("""{"a":{"old":null},"keep":true}""", """{"a":{"new":null},"keep":true}""")]
    public void UnsafeRenameCandidatesPreserveCorrectBehavior(string original, string modified)
    {
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
        }
    }

    [TestMethod]
    public void EqualObjectsWithDifferentPropertyOrderCanMoveAlongsideOtherEdits()
    {
        string value = new string('z', 300);
        string original = JsonSerializer.Serialize(new
        {
            group = new { old = new { first = value, second = 2 }, changed = 1, keep = value }
        });
        string modified = JsonSerializer.Serialize(new
        {
            group = new { renamed = new { second = 2, first = value }, changed = 3, keep = value }
        });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsTrue(PatchTestHelpers.ParseOperations(patch).AsArray().Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
        }
    }

    [TestMethod]
    public void ReorderDuplicatesAndLengthBoundaryRoundTripInBothDirections()
    {
        foreach (int length in new[] { 12, 256, 257 })
        {
            string[] values = Enumerable.Range(0, length)
                .Select(i => $"{(length == 12 ? i % 5 : i):D3}-{new string('x', 60)}").ToArray();
            string original = JsonSerializer.Serialize(new { items = values });
            string modified = JsonSerializer.Serialize(new { items = values.Skip(4).Concat(values.Take(4)) });
            foreach (bool indented in new[] { false, true })
            foreach ((string before, string after) in new[] { (original, modified), (modified, original) })
            {
                string patch = JsonMorph.GeneratePatch(before, after, indented);
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(JsonMorph.ApplyPatch(before, patch))));
            }
        }
    }

    [TestMethod]
    public void ReorderedObjectsWithLocalEditsUseMovesOnlyForUnambiguousMatches()
    {
        JsonObject[] originalItems = Enumerable.Range(0, 12).Select(index => new JsonObject
        {
            ["label"] = $"record-{index:D2}",
            ["details"] = $"details-{index:D2}-" + new string((char)('a' + index % 26), 160),
            ["revision"] = 0,
            ["enabled"] = true
        }).ToArray();

        foreach (int rotation in new[] { 3, 9 })
        {
            JsonObject[] modifiedItems = Enumerable.Range(0, originalItems.Length)
                .Select(index => (JsonObject)originalItems[(index + rotation) % originalItems.Length].DeepClone())
                .ToArray();
            foreach (JsonObject item in modifiedItems)
                item["revision"] = 1;

            string original = JsonSerializer.Serialize(new { items = originalItems });
            string modified = JsonSerializer.Serialize(new { items = modifiedItems });
            foreach (bool indented in new[] { false, true })
            foreach ((string before, string after) in new[] { (original, modified), (modified, original) })
            {
                string patch = JsonMorph.GeneratePatch(before, after, indented);
                JsonArray operations = PatchTestHelpers.ParseOperations(patch).AsArray();
                Assert.IsTrue(operations.Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
                Assert.IsTrue(operations.Any(operation => operation!["op"]!.GetValue<string>() == "rp"));
                Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(JsonMorph.ApplyPatch(before, patch))));
            }
        }

        JsonObject[] duplicateItems = Enumerable.Range(0, 12).Select(index =>
        {
            int group = index / 2;
            return new JsonObject
            {
                ["label"] = $"record-{group:D2}",
                ["details"] = $"details-{group:D2}",
                ["revision"] = 0
            };
        }).ToArray();
        JsonObject[] duplicateEdits = Enumerable.Range(0, duplicateItems.Length)
            .Select(index => (JsonObject)duplicateItems[(index + 4) % duplicateItems.Length].DeepClone())
            .ToArray();
        foreach (JsonObject item in duplicateEdits)
            item["revision"] = 1;

        string duplicateBefore = JsonSerializer.Serialize(new { items = duplicateItems });
        string duplicateAfter = JsonSerializer.Serialize(new { items = duplicateEdits });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(duplicateBefore, duplicateAfter, indented);
            Assert.IsFalse(PatchTestHelpers.ParseOperations(patch).AsArray().Any(operation => operation!["op"]!.GetValue<string>() == "mv"));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(duplicateAfter), JsonNode.Parse(JsonMorph.ApplyPatch(duplicateBefore, patch))));
        }
    }

    [TestMethod]
    [DataRow("""{"~\/":[[1,2,3],[4,5]]}""", """{"~\/":[[1,3],[4,5,6,7]]}""")]
    [DataRow("""[1,1,2,2,3]""", """[1,7,8,1,2,2,3]""")]
    [DataRow("""{"items":["\u00e9","😀","quote\""]}""", """{"items":["😀","quote\"","\u00e9"]}""")]
    [DataRow("""{"items":[null,1,null,2]}""", """{"items":[null,2]}""")]
    public void GeneratedAlternativesRoundTrip(string original, string modified)
    {
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch, original))));
            string reverse = JsonMorph.GeneratePatch(modified, original, indented);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(original), JsonNode.Parse(JsonMorph.ApplyPatch(modified, reverse, modified))));
        }
    }

    [TestMethod]
    public void MultiPatchSequenceRoundTripsNestedChangesAndDuplicateArrayValues()
    {
        string[] documents =
        [
            """{"account":{"name":"A","flags":[]},"events":["same","same","old"]}""",
            """{"account":{"name":"A.","flags":["beta"]},"events":["same","old","same"]}""",
            """{"account":{"name":"A.","flags":["beta","ready"]},"events":["same","new","old","same"]}"""
        ];

        foreach (bool indented in new[] { false, true })
        {
            string[] patches = Enumerable.Range(0, documents.Length - 1)
                .Select(index => JsonMorph.GeneratePatch(documents[index], documents[index + 1], indented))
                .ToArray();

            Assert.HasCount(2, patches);
            Assert.IsTrue(JsonNode.DeepEquals(
                JsonNode.Parse(documents[^1]),
                JsonNode.Parse(JsonMorph.ApplyPatches(documents[0], patches, indented))));

            string replayed = documents[0];
            foreach (string patch in patches)
                replayed = JsonMorph.ApplyPatch(replayed, patch, writeIndented: false);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(documents[^1]), JsonNode.Parse(replayed)));
        }
    }

    [TestMethod]
    public void DispersedArrayEditsUseSmallerApplicableOperations()
    {
        string[] values = Enumerable.Range(0, 20).Select(i => $"{i:D2}-{new string('x', 80)}").ToArray();
        string[] inserted = values.Take(3).Concat(["first"]).Concat(values.Skip(3).Take(9))
            .Concat(["second"]).Concat(values.Skip(12)).ToArray();
        string original = JsonSerializer.Serialize(new { items = values });
        string modified = JsonSerializer.Serialize(new { items = inserted });

        foreach (bool indented in new[] { false, true })
        foreach ((string before, string after) in new[] { (original, modified), (modified, original) })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.HasCount(2, PatchTestHelpers.ParseOperations(patch).AsArray());
            Assert.IsLessThan(Encoding.UTF8.GetByteCount(after), Encoding.UTF8.GetByteCount(patch));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(JsonMorph.ApplyPatch(before, patch, before))));
        }
    }

    [TestMethod]
    public void AlignmentHandlesMixedChangesDuplicatesNullsAndEscapedPaths()
    {
        string[] values = Enumerable.Range(0, 18).Select(i => $"{i:D2}-{new string('y', 80)}").ToArray();
        string before = JsonSerializer.Serialize(new Dictionary<string, object?> { ["a/~"] = values });
        string after = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["a/~"] = values.Take(3).Concat(["replacement"]).Concat(values.Skip(5).Take(6))
                .Concat(["inserted"]).Concat(values.Skip(11)).ToArray()
        });
        foreach (bool indented in new[] { false, true })
        {
            string patch = JsonMorph.GeneratePatch(before, after, indented);
            Assert.IsLessThan(200, Encoding.UTF8.GetByteCount(patch));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(after), JsonNode.Parse(JsonMorph.ApplyPatch(before, patch))));
        }

        string[] documents =
        [
            """[[null,"a","a",{"v":1},"b",null,"c"]]""",
            """[["a",null,"new","a",{"v":2},"b",null,"c"]]""",
            """[["a",{"v":2},null,"c","new",null]]"""
        ];
        foreach (bool indented in new[] { false, true })
        for (int i = 0; i < documents.Length - 1; i++)
        {
            string patch = JsonMorph.GeneratePatch(documents[i], documents[i + 1], indented);
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(documents[i + 1]), JsonNode.Parse(JsonMorph.ApplyPatch(documents[i], patch))));
        }
    }

    [TestMethod]
    public void SeededArrayEditsRoundTripAtAndBeyondAlignmentLimit()
    {
        var random = new Random(20261209);
        foreach (int count in new[] { 4, 30, 33, 65 })
        for (int iteration = 0; iteration < 12; iteration++)
        {
            var before = new JsonArray(Enumerable.Range(0, count)
                .Select(i => (JsonNode?)JsonValue.Create(i % 7 == 0 ? null : $"item-{i % 11}-{new string('z', 40)}")).ToArray());
            var after = before.DeepClone().AsArray();
            for (int edit = 0; edit < 5; edit++)
            {
                if (random.Next(2) == 0 && after.Count > 0)
                    after.RemoveAt(random.Next(after.Count));
                else
                    after.Insert(random.Next(after.Count + 1), JsonValue.Create($"new-{iteration}-{edit}"));
            }
            foreach (bool indented in new[] { false, true })
            {
                string original = before.ToJsonString();
                string modified = after.ToJsonString();
                string patch = JsonMorph.GeneratePatch(original, modified, indented);
                Assert.IsTrue(JsonNode.DeepEquals(after, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))),
                    $"count={count}, iteration={iteration}, indented={indented}, patch={patch}");
            }

        }
    }

    [TestMethod]
    public void LargeArrayAnchorsHandleDispersedEditsAndDuplicates()
    {
        string[] values = Enumerable.Range(0, 160)
            .Select(i => i % 4 == 0 ? "duplicate" : $"item-{i:D3}-{new string('x', 80)}").ToArray();
        string[] changed = values.Take(10).Concat(["first"]).Concat(values.Skip(10).Take(100))
            .Concat(["second"]).Concat(values.Skip(110)).ToArray();
        string before = JsonSerializer.Serialize(new Dictionary<string, object> { ["a/~"] = values });
        string after = JsonSerializer.Serialize(new Dictionary<string, object> { ["a/~"] = changed });

        foreach (bool indented in new[] { false, true })
        foreach ((string original, string modified) in new[] { (before, after), (after, before) })
        {
            string patch = JsonMorph.GeneratePatch(original, modified, indented);
            Assert.HasCount(2, PatchTestHelpers.ParseOperations(patch).AsArray());
            Assert.IsLessThan(250, Encoding.UTF8.GetByteCount(patch));
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(modified), JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))));
        }
    }

    [TestMethod]
    public void LargeArrayAnchorsRoundTripRandomMixedEdits()
    {
        var random = new Random(20261209);
        for (int iteration = 0; iteration < 30; iteration++)
        {
            var before = new JsonArray(Enumerable.Range(0, 100)
                .Select(i => (JsonNode?)JsonValue.Create(i % 5 == 0 ? "duplicate" : $"value-{i:D3}")).ToArray());
            var after = before.DeepClone().AsArray();
            for (int edit = 0; edit < 6; edit++)
            {
                if (random.Next(2) == 0)
                    after.RemoveAt(random.Next(after.Count));
                else
                    after.Insert(random.Next(after.Count + 1), JsonValue.Create($"new-{iteration}-{edit}"));
            }
            foreach (bool indented in new[] { false, true })
            {
                string original = before.ToJsonString();
                string patch = JsonMorph.GeneratePatch(original, after.ToJsonString(), indented);
                Assert.IsTrue(JsonNode.DeepEquals(after, JsonNode.Parse(JsonMorph.ApplyPatch(original, patch))),
                    $"iteration={iteration}, indented={indented}, patch={patch}");
            }
        }
    }
}

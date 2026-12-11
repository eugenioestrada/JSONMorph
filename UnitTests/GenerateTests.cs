using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using JSONMorph;

namespace UnitTests;

[TestClass]
public sealed class GenerateTests
{
  [TestMethod]
  [DataRow("""["first"]""", """["first","second"]""")]
  [DataRow("""["first"]""", """["first","second","third"]""")]
  [DataRow("""[["first"]]""", """[["first","second"]]""")]
  [DataRow("""[["first"]]""", """[["first"],["second"]]""")]
  [DataRow("""{"items":[["first"]]}""", """{"items":[["first"],["second"],["third"]]}""")]
  [DataRow("""[["first"]]""", """[["first","second","third"]]""")]
  public void GenerateArrayAppendRoundTrips(string originalJson, string modifiedJson)
  {
    string patch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(modifiedJson, JsonMorph.ApplyPatch(originalJson, patch));
  }

  [TestMethod]
  public void GeneratePatchSupportsCompactFormattingWithoutChangingDefault()
  {
    const string originalJson = """{"Tag":["current"]}""";
    const string modifiedJson = """{"Tag":["current","saved"]}""";

    string compact = JsonMorph.GeneratePatch(originalJson, modifiedJson, writeIndented: false);
    string indented = JsonMorph.GeneratePatch(originalJson, modifiedJson, writeIndented: true);

    Assert.AreEqual("""[{"op":"a","p":"/Tag/1","v":"saved"}]""", compact);
    StringAssert.Contains(indented, "\n");
    Assert.AreEqual(JsonMorph.GeneratePatch(originalJson, modifiedJson), indented);
    AssertJsonEquivalent(modifiedJson, JsonMorph.ApplyPatch(originalJson, compact));
  }

  [TestMethod]
  [DataRow(false, false)]
  [DataRow(true, false)]
  [DataRow(false, true)]
  [DataRow(true, true)]
  public void UnicodeOutputIsOptInAndPreservesEscapingAndReplay(bool indented, bool textRanges)
  {
    const string before = """{"café<&>":"old"}""";
    const string after = """{"café<&>":"漢字 café <script>&'\"\\\n\u2028 😀"}""";

    string baseline = JsonMorph.GeneratePatch(before, after, indented, textRanges);
    string explicitDefault = JsonMorph.GeneratePatch(before, after, indented, textRanges, false);
    string unicode = JsonMorph.GeneratePatch(before, after, indented, textRanges, true);

    Assert.AreEqual(baseline, explicitDefault);
    Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(baseline), JsonNode.Parse(unicode)));
    StringAssert.Contains(unicode, "café");
    StringAssert.Contains(unicode, "漢字");
    Assert.IsFalse(unicode.Contains('<') || unicode.Contains('>') || unicode.Contains('&') || unicode.Contains('\''));
    StringAssert.Contains(unicode, "\\u2028");
    StringAssert.Contains(unicode, "\\u0022");
    StringAssert.Contains(unicode, "\\\\");
    AssertJsonEquivalent(after, JsonMorph.ApplyPatch(before, unicode));
    AssertJsonEquivalent(after, JsonMorph.ApplyPatch(before, baseline));
  }

  [TestMethod]
  public void GenerateReplacePatchTest()
  {
    string originalJson = """
        {
          "name": "John",
          "age": 30
        }
        """;
    string modifiedJson = """
        {
          "name": "Jane",
          "age": 30
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/name",
            "v": "Jane"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAppendPatchTest()
  {
    string originalJson = """
        {
          "fruits": [
            "apple",
            "banana"
          ]
        }
        """;
    string modifiedJson = """
        {
          "fruits": [
            "apple",
            "banana",
            "cherry"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/fruits/2",
            "v": "cherry"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateRemovePatchTest()
  {
    string originalJson = """
        {
          "name": "John",
          "age": 30
        }
        """;
    string modifiedJson = """
        {
          "name": "John"
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rm",
            "p": "/age"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateMultiplePatchTest()
  {
    string originalJson = """
        {
          "name": "John",
          "age": 30,
          "fruits": [
            "apple",
            "banana"
          ]
        }
        """;
    string modifiedJson = """
        {
          "name": "Jane",
          "fruits": [
            "apple",
            "banana",
            "cherry"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/name",
            "v": "Jane"
          },
          {
            "op": "a",
            "p": "/fruits/2",
            "v": "cherry"
          },
          {
            "op": "rm",
            "p": "/age"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateRemoveIndexOfArrayPatchTest()
  {
    string originalJson = """
        {
          "fruits": [
            "apple",
            "banana",
            "cherry"
          ]
        }
        """;
    string modifiedJson = """
        {
          "fruits": [
            "apple",
            "cherry"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rm",
            "p": "/fruits/1"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAppendToIndexPatchTest()
  {
    string originalJson = """
        {
          "fruits": [
            "apple",
            "banana"
          ]
        }
        """;
    string modifiedJson = """
        {
          "fruits": [
            "apple",
            "cherry",
            "banana"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/fruits/1",
            "v": "cherry"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAppendComplexObjectPatchTest()
  {
    string originalJson = """
        {
          "employees": []
        }
        """;
    string modifiedJson = """
        {
          "employees": [
            {
              "name": "Alice",
              "age": 28,
              "department": "HR"
            }
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/employees/0",
            "v": {
              "name": "Alice",
              "age": 28,
              "department": "HR"
            }
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateReplaceComplexObjectPatchTest()
  {
    string originalJson = """
        {
          "employee": {
            "name": "Bob",
            "age": 35,
            "department": "IT"
          }
        }
        """;
    string modifiedJson = """
        {
          "employee": {
            "name": "Robert",
            "age": 36,
            "department": "IT"
          }
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/employee",
            "v": {
              "name": "Robert",
              "age": 36,
              "department": "IT"
            }
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateReplaceInObjectInArrayPatchTest()
  {
    string originalJson = """
        {
          "employees": [
            {
              "name": "Charlie",
              "age": 40
            },
            {
              "name": "Diana",
              "age": 32
            }
          ]
        }
        """;
    string modifiedJson = """
        {
          "employees": [
            {
              "name": "Charlie",
              "age": 40
            },
            {
              "name": "Dina",
              "age": 32
            }
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/employees/1/name",
            "v": "Dina"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateReplaceWithEscapedPathTest()
  {
    string originalJson = """
        {
          "complex/name": "old",
          "~section": {
            "value": 1
          }
        }
        """;
    string modifiedJson = """
        {
          "complex/name": "new",
          "~section": {
            "value": 1
          }
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/complex~1name",
            "v": "new"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAppendNestedArrayPatchTest()
  {
    string originalJson = """
        {
          "teams": [
            {
              "name": "Alpha",
              "members": [
                "Ann",
                "Abe"
              ]
            }
          ]
        }
        """;
    string modifiedJson = """
        {
          "teams": [
            {
              "name": "Alpha",
              "members": [
                "Ann",
                "Abe",
                "Amy"
              ]
            }
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/teams/0/members/2",
            "v": "Amy"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateRemoveDeepPropertyPatchTest()
  {
    string originalJson = """
        {
          "department": {
            "name": "Sales",
            "metrics": {
              "targets": {
                "q1": 100
              },
              "achieved": {
                "q1": 90
              }
            }
          }
        }
        """;
    string modifiedJson = """
        {
          "department": {
            "name": "Sales",
            "metrics": {
              "achieved": {
                "q1": 90
              }
            }
          }
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rm",
            "p": "/department/metrics/targets"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAddNewPropertyPatchTest()
  {
    string originalJson = """
        {
          "employee": {
            "name": "Chris"
          }
        }
        """;
    string modifiedJson = """
        {
          "employee": {
            "name": "Chris",
            "role": "Manager"
          }
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/employee/role",
            "v": "Manager"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateRootReplacePrimitiveToObjectPatchTest()
  {
    string originalJson = "42";
    string modifiedJson = """
        {
          "value": 42
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "",
            "v": {
              "value": 42
            }
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateArrayReorderPatchTest()
  {
    string originalJson = """
        {
          "fruits": [
            "apple",
            "banana",
            "cherry"
          ]
        }
        """;
    string modifiedJson = """
        {
          "fruits": [
            "cherry",
            "apple",
            "banana"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "mv",
            "p": "/fruits/0",
            "f": "/fruits/2"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateArrayMultiMovePatchProducesListDiff()
  {
    string originalJson = """
        {
          "values": [
            "one with a long unique value",
            "two with a long unique value",
            "three with a long unique value",
            "four with a long unique value"
          ]
        }
        """;
    string modifiedJson = """
        {
          "values": [
            "three with a long unique value",
            "four with a long unique value",
            "one with a long unique value",
            "two with a long unique value"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "ld",
            "p": "/values",
            "v": {
              "m": [
                {
                  "f": 2,
                  "t": 0
                },
                {
                  "f": 3,
                  "t": 1
                }
              ]
            }
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson, writeIndented: false);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GeneratePatchMixedOperationsTest()
  {
    string originalJson = """
        {
          "employee": {
            "name": "Chris",
            "skills": [
              "csharp",
              "sql"
            ],
            "details": {
              "title": "Engineer",
              "location": "NYC"
            }
          },
          "active": true,
          "tags": [
            "backend",
            "api"
          ]
        }
        """;
    string modifiedJson = """
        {
          "employee": {
            "name": "Christian",
            "skills": [
              "csharp",
              "azure",
              "sql"
            ],
            "details": {
              "title": "Senior Engineer",
              "location": "Remote"
            },
            "level": 3
          },
          "active": true,
          "tags": [
            "backend"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/employee",
            "v": {
              "name": "Christian",
              "skills": [
                "csharp",
                "azure",
                "sql"
              ],
              "details": {
                "title": "Senior Engineer",
                "location": "Remote"
              },
              "level": 3
            }
          },
          {
            "op": "rm",
            "p": "/tags/1"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GeneratePatchObjectDiffEmitsTargetedOperationsWhenCheaper()
  {
    string sharedBio = new string('x', 256);

    var originalDocument = new
    {
      employee = new
      {
        name = "Chris",
        meta = new
        {
          location = "NYC",
          department = "Sales",
          bio = sharedBio
        }
      }
    };

    var modifiedDocument = new
    {
      employee = new
      {
        name = "Chris",
        meta = new
        {
          location = "Remote",
          department = "Sales",
          bio = sharedBio,
          region = "NA"
        }
      }
    };

    string originalJson = JsonSerializer.Serialize(originalDocument);
    string modifiedJson = JsonSerializer.Serialize(modifiedDocument);

    string patchJson = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    JsonNode? patchNode = JsonNode.Parse(patchJson);
    Assert.IsNotNull(patchNode, "Generated patch should parse to JSON.");
    Assert.IsTrue(patchNode is JsonArray, "Patch root should be an array.");

    var operations = (JsonArray)patchNode;
    Assert.AreEqual(2, operations.Count, "Expected exactly two targeted operations.");

    bool locationUpdated = false;
    bool regionAdded = false;

    foreach (JsonNode? operationNode in operations)
    {
      Assert.IsNotNull(operationNode);
      JsonObject operation = operationNode.AsObject();
      string opCode = operation["op"]!.GetValue<string>();
      string path = operation["p"]!.GetValue<string>();

      if (path == "/employee/meta/region")
      {
        Assert.AreEqual("a", opCode, "Region change should be an add operation.");
        Assert.AreEqual("NA", operation["v"]!.GetValue<string>());
        regionAdded = true;
      }
      else
      {
        Assert.AreEqual("/employee/meta/location", path, "Unexpected path mutated in meta object.");
        Assert.IsTrue(opCode is "td" or "rp", "Location update should be emitted as td or rp.");
        string updatedValue = opCode == "td"
          ? operation["v"]!.AsObject()["it"]!.GetValue<string>()
          : operation["v"]!.GetValue<string>();
        Assert.AreEqual("Remote", updatedValue, "Location should be updated to Remote.");
        locationUpdated = true;
      }
    }

    Assert.IsTrue(locationUpdated, "Location mutation was not emitted.");
    Assert.IsTrue(regionAdded, "Region addition was not emitted.");
  }

  [TestMethod]
  public void GeneratePatchLargeObjectPrefersSingleReplace()
  {
    Dictionary<string, bool> originalSettings = Enumerable.Range(0, 40)
      .ToDictionary(i => $"feature{i:D2}", _ => false);
    Dictionary<string, bool> modifiedSettings = originalSettings.Keys
      .ToDictionary(key => key, _ => true);

    var originalDocument = new
    {
      metadata = new { owner = "ops" },
      settings = originalSettings
    };

    var modifiedDocument = new
    {
      metadata = new { owner = "ops" },
      settings = modifiedSettings
    };

    string originalJson = JsonSerializer.Serialize(originalDocument);
    string modifiedJson = JsonSerializer.Serialize(modifiedDocument);

    string patchJson = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    JsonNode? patchNode = JsonNode.Parse(patchJson);
    Assert.IsNotNull(patchNode, "Generated patch should parse to JSON.");
    JsonArray operations = patchNode.AsArray();
    Assert.AreEqual(1, operations.Count, "Expected a single replace operation.");

    JsonObject operation = operations[0]!.AsObject();
    Assert.AreEqual("rp", operation["op"]!.GetValue<string>(), "Patch should use replace.");
    Assert.AreEqual("/settings", operation["p"]!.GetValue<string>(), "Replace should target the settings object.");

    JsonNode? valueNode = operation["v"];
    Assert.IsNotNull(valueNode, "Replace operation must include a value payload.");

    JsonNode expectedSettings = JsonNode.Parse(JsonSerializer.Serialize(modifiedSettings))!;
    Assert.IsTrue(JsonNode.DeepEquals(expectedSettings, valueNode), "Replace payload should match the modified settings.");
  }

  [TestMethod]
  public void GeneratePatchLargeArrayReorderIsSmallerThanReplacement()
  {
    const int length = 260;
    int[] originalValues = Enumerable.Range(0, length).ToArray();
    int[] rotatedValues = originalValues.Select(i => (i + 1) % length).ToArray();

    string originalJson = JsonSerializer.Serialize(new { values = originalValues });
    string modifiedJson = JsonSerializer.Serialize(new { values = rotatedValues });

    string patchJson = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    JsonNode? patchNode = JsonNode.Parse(patchJson);
    Assert.IsNotNull(patchNode, "Generated patch should parse to JSON.");
    var replacement = new JsonArray(new JsonObject
    {
      ["op"] = "rp",
      ["p"] = "/values",
      ["v"] = JsonSerializer.SerializeToNode(rotatedValues)
    });
    string replacementJson = replacement.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    Assert.IsLessThan(System.Text.Encoding.UTF8.GetByteCount(replacementJson), System.Text.Encoding.UTF8.GetByteCount(patchJson));
    AssertJsonEquivalent(modifiedJson, JsonMorph.ApplyPatch(originalJson, patchJson));
  }

  [TestMethod]
  public void GeneratePatchPrefersTextDiffForLocalizedStringChanges()
  {
    string prefix = new string('a', 80);
    string suffix = new string('b', 80);
    string originalBody = prefix + "mid" + suffix;
    string modifiedBody = prefix + "mighty" + suffix;

    string originalJson = JsonSerializer.Serialize(new { article = originalBody });
    string modifiedJson = JsonSerializer.Serialize(new { article = modifiedBody });

    string patchJson = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    JsonNode? patchNode = JsonNode.Parse(patchJson);
    Assert.IsNotNull(patchNode, "Generated patch should parse to JSON.");
    JsonArray operations = patchNode.AsArray();
    Assert.AreEqual(1, operations.Count, "Expected a single text diff operation.");

    JsonObject operation = operations[0]!.AsObject();
    Assert.AreEqual("td", operation["op"]!.GetValue<string>(), "Localized string mutation should use text diff.");
    Assert.AreEqual("/article", operation["p"]!.GetValue<string>());

    JsonObject payload = operation["v"]!.AsObject();
    Assert.AreEqual(prefix.Length + 2, payload["s"]!.GetValue<int>(), "Text diff should account for the matching 'mi' prefix.");
    Assert.AreEqual(1, payload["dl"]!.GetValue<int>(), "Only the differing character should be removed.");
    Assert.AreEqual("ghty", payload["it"]!.GetValue<string>(), "Inserted text should represent the localized change.");
  }

  [TestMethod]
  public void GeneratePatchRoundTripProducesModifiedDocument()
  {
    string originalJson = """
        {
          "project": {
            "name": "Atlas",
            "owners": [
              "alice",
              "bob"
            ],
            "metadata": {
              "status": "draft",
              "version": 1,
              "tags": [
                "alpha",
                "internal"
              ]
            }
          },
          "published": false
        }
        """;
    string modifiedJson = """
        {
          "project": {
            "name": "Atlas",
            "owners": [
              "alice",
              "bob",
              "charlie"
            ],
            "metadata": {
              "status": "released",
              "version": 2,
              "tags": [
                "alpha",
                "public"
              ],
              "notes": "Launched"
            }
          },
          "published": true
        }
        """;

    string patchJson = JsonMorph.GeneratePatch(originalJson, modifiedJson);
    string resultJson = JsonMorph.ApplyPatch(originalJson, patchJson);

    AssertJsonEquivalent(modifiedJson, resultJson);

    JsonNode? patchNode = JsonNode.Parse(patchJson);
    Assert.IsNotNull(patchNode);
    Assert.IsTrue(patchNode is JsonArray { Count: > 0 });
  }

  [TestMethod]
  public void GeneratePatchFormatsNumbersInvariantly()
  {
    CultureInfo originalCulture = CultureInfo.CurrentCulture;
    try
    {
      CultureInfo.CurrentCulture = new CultureInfo("fr-FR");

      string originalJson = """
            {
              "value": 1.5
            }
            """;
      string modifiedJson = """
            {
              "value": 2.75
            }
            """;
      string expectedPatch = """
            [
              {
                "op": "rp",
                "p": "/value",
                "v": 2.75
              }
            ]
            """;

      string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

      AssertJsonEquivalent(expectedPatch, resultPatch);
    }
    finally
    {
      CultureInfo.CurrentCulture = originalCulture;
    }
  }

  private static void AssertJsonEquivalent(string expectedJson, string actualJson)
  {
    JsonNode? expectedNode = JsonNode.Parse(expectedJson);
    JsonNode? actualNode = JsonNode.Parse(actualJson);

    Assert.IsNotNull(expectedNode, "Expected JSON could not be parsed.");
    Assert.IsNotNull(actualNode, "Actual JSON could not be parsed.");
    Assert.IsTrue(JsonNode.DeepEquals(expectedNode, actualNode), "JSON documents differ.");
  }

  [TestMethod]
  public void GenerateAddNewTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Person": [
            "persona1",
            "persona2"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Person",
            "v": [
              "persona1",
              "persona2"
            ]
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAddSlugToExistingTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3",
            "slug4"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Section/3",
            "v": "slug4"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateRemoveSlugFromTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rm",
            "p": "/Section/1"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateReplaceSlugInTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "new-slug",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/Tag/1",
            "v": "new-slug"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateClearTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/Section",
            "v": []
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAddSlugToEmptyTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "first-slug"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Section/0",
            "v": "first-slug"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateRemoveEntireTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rm",
            "p": "/Tag"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateMultipleTaxonomyOperationsTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3",
            "slug4"
          ],
          "Tag": [
            "slug2",
            "slug3"
          ],
          "Person": [
            "persona1",
            "persona2"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Section/3",
            "v": "slug4"
          },
          {
            "op": "rm",
            "p": "/Tag/0"
          },
          {
            "op": "a",
            "p": "/Person",
            "v": [
              "persona1",
              "persona2"
            ]
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateReplaceMultipleSlugsTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "new-slug1",
            "slug2",
            "new-slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "rp",
            "p": "/Section",
            "v": ["new-slug1", "slug2", "new-slug3"]
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateReorderSlugsInTaxonomyTest()
  {
    string originalJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug3",
            "slug1",
            "slug2"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "mv",
            "p": "/Section/0",
            "f": "/Section/2"
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAddFirstTaxonomyToEmptyObjectTest()
  {
    string originalJson = """
        {
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Section",
            "v": [
              "slug1",
              "slug2"
            ]
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateBuildCompleteTaxonomyFromEmptyObjectTest()
  {
    string originalJson = """
        {
        }
        """;
    string modifiedJson = """
        {
          "Section": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Tag": [
            "slug1",
            "slug2",
            "slug3"
          ],
          "Person": [
            "persona1",
            "persona2"
          ]
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Section",
            "v": [
              "slug1",
              "slug2",
              "slug3"
            ]
          },
          {
            "op": "a",
            "p": "/Tag",
            "v": [
              "slug1",
              "slug2",
              "slug3"
            ]
          },
          {
            "op": "a",
            "p": "/Person",
            "v": [
              "persona1",
              "persona2"
            ]
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }

  [TestMethod]
  public void GenerateAddEmptyTaxonomyToEmptyObjectTest()
  {
    string originalJson = """
        {
        }
        """;
    string modifiedJson = """
        {
          "Section": []
        }
        """;
    string expectedPatch = """
        [
          {
            "op": "a",
            "p": "/Section",
            "v": []
          }
        ]
        """;

    string resultPatch = JsonMorph.GeneratePatch(originalJson, modifiedJson);

    AssertJsonEquivalent(expectedPatch, resultPatch);

    // Verify reversibility
    string appliedJson = JsonMorph.ApplyPatch(originalJson, resultPatch);
    AssertJsonEquivalent(modifiedJson, appliedJson);
    string reversePatch = JsonMorph.GeneratePatch(appliedJson, originalJson);
    string revertedJson = JsonMorph.ApplyPatch(appliedJson, reversePatch);
    AssertJsonEquivalent(originalJson, revertedJson);
  }
}


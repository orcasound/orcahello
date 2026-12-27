using AIForOrcas.Client.Web.Models;
using AIForOrcas.DTO.API;

namespace AIForOrcas.Client.Web.Tests.Unit;

[TestClass]
public class DetectionMinuteTests
{
    [TestMethod]
    public void CreateDetectionMinutes_GroupsByMinuteAndHydrophone()
    {
        var timestamp = new DateTime(2025, 1, 2, 12, 34, 0, DateTimeKind.Utc);
        var first = new Detection { Timestamp = timestamp.AddSeconds(3), Location = new Location { Id = "lab", Name = "Old name" } };
        var sameMinute = new Detection { Timestamp = timestamp.AddSeconds(59), Location = new Location { Id = "lab", Name = "New name" } };
        var otherHydrophone = new Detection { Timestamp = timestamp.AddSeconds(3), Location = new Location { Id = "other" } };
        var nextMinute = new Detection { Timestamp = timestamp.AddMinutes(1), Location = new Location { Id = "lab" } };
        var noLocation = new Detection { Timestamp = timestamp.AddSeconds(4) };

        var minutes = DetectionMinute.CreateDetectionMinutes(new List<Detection>
        {
            first, sameMinute, otherHydrophone, nextMinute, noLocation
        });

        Assert.AreEqual(4, minutes.Count);
        CollectionAssert.AreEqual(new[] { first, sameMinute }, minutes[0].Detections);
        Assert.AreSame(otherHydrophone, minutes[1].Detections.Single());
        Assert.AreSame(nextMinute, minutes[2].Detections.Single());
        Assert.IsNull(minutes[3].Location);
        Assert.AreSame(noLocation, minutes[3].Detections.Single());
    }

    [TestMethod]
    public void CreateDetectionMinutes_EmptyOrNull_ReturnsNoMinutes()
    {
        Assert.AreEqual(0, DetectionMinute.CreateDetectionMinutes(null).Count);
        Assert.AreEqual(0, DetectionMinute.CreateDetectionMinutes(new List<Detection>()).Count);
    }

    [TestMethod]
    public void AggregatedProperties_CombineDistinctValuesAndReviewState()
    {
        var first = new Detection
        {
            Id = "first",
            AudioUri = "audio",
            SpectrogramUri = "image",
            Reviewed = true,
            Moderator = " Alice ",
            ModelId = "FastAI",
            Tags = "whale; orca",
            Comments = "clear calls",
            GlobalPredictionLabel = "Orca",
            Moderated = new DateTime(2025, 1, 1)
        };
        var second = new Detection
        {
            Reviewed = false,
            Moderator = "alice",
            ModelId = "AudioSet",
            Tags = "ORCA; vessel",
            Found = "yes",
            Comments = "clear calls",
            GlobalPredictionLabel = "orca",
            Moderated = new DateTime(2025, 1, 2)
        };
        var third = new Detection { Comments = "boat", GlobalPredictionLabel = "Boat" };
        var minute = new DetectionMinute { Detections = new List<Detection> { first, second, third } };

        Assert.AreEqual("first", minute.Id);
        Assert.AreEqual("audio", minute.AudioUri);
        Assert.AreEqual("image", minute.SpectrogramUri);
        Assert.IsFalse(minute.Reviewed);
        Assert.AreEqual(second.Moderated, minute.Moderated);
        Assert.AreEqual("Alice", minute.Moderator);
        Assert.AreEqual("OrcaHello", minute.AIModel);
        Assert.AreEqual("yes", minute.Found);
        Assert.AreEqual("clear calls; boat", minute.Comments);
        CollectionAssert.AreEquivalent(new[] { "whale", "orca", "vessel" }, minute.TagList);
        CollectionAssert.AreEqual(new[] { "Boat", "Orca" }, minute.GlobalPredictionLabels);
        CollectionAssert.Contains(minute.SuggestedTagList, "srkw");
        CollectionAssert.DoesNotContain(minute.SuggestedTagList, "orca");
    }

    [TestMethod]
    [DataRow("FastAI")]
    [DataRow("AudioSet")]
    public void AnnotationTimeScale_LegacyModels_IsSixtySeconds(string modelId)
    {
        Assert.AreEqual(60m, DetectionMinute.AnnotationTimeScale(modelId));
    }

    [TestMethod]
    [DataRow("orcasound/orcahello-srkw-detector-v1.030926")]
    [DataRow("davethaler/whale-call-detector")]
    [DataRow("OrcaHello")]
    [DataRow("fastai")]
    [DataRow("FastAI-2")]
    [DataRow("")]
    public void AnnotationTimeScale_OtherModels_UseTheClipDuration(string modelId)
    {
        Assert.IsNull(DetectionMinute.AnnotationTimeScale(modelId));
    }

    [TestMethod]
    public void AnnotationTimeScale_NoModelId_UsesTheClipDuration()
    {
        Assert.IsNull(DetectionMinute.AnnotationTimeScale(null));
    }

    [TestMethod]
    public void Annotations_AreCopiedAndSortedByStartThenEnd()
    {
        var later = new Annotation { Id = 1, StartTime = 3, EndTime = 4, Confidence = 90, Label = "orca" };
        var longFirst = new Annotation { Id = 2, StartTime = 1, EndTime = 3 };
        var shortFirst = new Annotation { Id = 3, StartTime = 1, EndTime = 2 };
        var minute = new DetectionMinute
        {
            Detections = new List<Detection>
            {
                new Detection { Annotations = new List<Annotation> { later, longFirst } },
                new Detection { Annotations = null },
                new Detection { Annotations = new List<Annotation> { shortFirst } }
            }
        };

        var annotations = minute.Annotations;

        CollectionAssert.AreEqual(new[] { 3, 2, 1 }, annotations.Select(a => a.Id).ToArray());
        Assert.AreNotSame(later, annotations[2]);
        Assert.AreEqual(later.Confidence, annotations[2].Confidence);
        Assert.AreEqual(later.Label, annotations[2].Label);
        annotations[2].Label = "changed";
        Assert.AreEqual("orca", later.Label);
    }

    [TestMethod]
    public void ModerationFields_SetOnEveryDetection()
    {
        var first = new Detection();
        var second = new Detection();
        var minute = new DetectionMinute { Detections = new List<Detection> { first, second } };

        minute.Found = "yes";
        minute.Comments = "calls";
        minute.Tags = "orca";

        foreach (var detection in minute.Detections)
        {
            Assert.AreEqual("yes", detection.Found);
            Assert.AreEqual("calls", detection.Comments);
            Assert.AreEqual("orca", detection.Tags);
        }
    }

    [TestMethod]
    [DataRow("PIGU", "pigu")]
    [DataRow("j POD", "J pod")]
    [DataRow("S7", "S7")]
    public void GetStandardTag_UsesHierarchySpelling(string tag, string expected)
    {
        Assert.AreEqual(expected, Detection.GetStandardTag(tag));
    }
}

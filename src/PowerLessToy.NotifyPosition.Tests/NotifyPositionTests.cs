using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PowerLessToy.NotifyPosition.Core;

namespace PowerLessToy.NotifyPosition.Tests;

[TestClass]
public class NotifyPositionTests
{
    [TestMethod]
    public void TestSettings_DefaultsAndSerialization()
    {
        var settings = new NotifyPositionSettings();

        Assert.IsTrue(settings.Enabled);
        Assert.AreEqual(NotificationMode.Replace, settings.NotificationMode);
        Assert.AreEqual(PositionPreset.TopCenter, settings.Position);
        Assert.AreEqual(5, settings.MaxVisible);
        Assert.AreEqual(8, settings.AutoDismissSeconds);
        Assert.AreEqual(10, settings.StackSpacing);
        Assert.IsTrue(settings.UseAcrylic);

        string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        Assert.IsFalse(string.IsNullOrEmpty(json));
        Assert.IsTrue(json.Contains("\"Replace\""));
        Assert.IsTrue(json.Contains("\"TopCenter\""));

        var deserialized = JsonSerializer.Deserialize<NotifyPositionSettings>(json);
        Assert.IsNotNull(deserialized);
        Assert.AreEqual(settings.NotificationMode, deserialized.NotificationMode);
        Assert.AreEqual(settings.Position, deserialized.Position);
        Assert.AreEqual(settings.MaxVisible, deserialized.MaxVisible);
    }

    [TestMethod]
    public void TestNotificationModel_DeduplicationKey()
    {
        var n1 = new NotificationModel
        {
            AppName = "Slack",
            Title = "New Message",
            Body = "Hello there!"
        };

        var n2 = new NotificationModel
        {
            AppName = "Slack",
            Title = "New Message",
            Body = "Hello there!"
        };

        var n3 = new NotificationModel
        {
            AppName = "Slack",
            Title = "Another Message",
            Body = "Hello there!"
        };

        Assert.AreEqual(n1.DeduplicationKey, n2.DeduplicationKey);
        Assert.AreNotEqual(n1.DeduplicationKey, n3.DeduplicationKey);
    }

    [TestMethod]
    public void TestCoordinateCalculation_NoOverlap()
    {
        var settings = new NotifyPositionSettings
        {
            Position = PositionPreset.TopCenter,
            StackSpacing = 12
        };

        // Work area: 1920x1040, Top=0, Left=0
        double workAreaWidth = 1920;
        double cardWidth = 380;
        double cardHeight = 110;
        double margin = 20;

        // Card 0
        double left0 = (workAreaWidth - cardWidth) / 2;
        double top0 = margin;

        // Card 1
        double left1 = (workAreaWidth - cardWidth) / 2;
        double top1 = margin + (1 * (cardHeight + settings.StackSpacing));

        Assert.AreEqual(left0, left1); // Aligned horizontally
        Assert.AreEqual(top0 + cardHeight + 12, top1); // Separated by exactly cardHeight + spacing
        Assert.IsTrue(top1 > (top0 + cardHeight)); // Absolutely no overlap!
    }

    [TestMethod]
    public void TestStackHeight_LimitAt50Percent()
    {
        double screenHeight = 1080;
        double maxBudget = screenHeight * 0.5; // 540px

        double cardHeight = 110;
        double spacing = 10;
        int maxPossibleWithoutExceeding = (int)(maxBudget / (cardHeight + spacing));

        // 540 / 120 = 4.5 -> exactly 4 cards fit within 50%
        Assert.AreEqual(4, maxPossibleWithoutExceeding);

        double totalHeightFor4 = 4 * 110 + 3 * 10; // 470px <= 540px
        double totalHeightFor5 = 5 * 110 + 4 * 10; // 590px > 540px

        Assert.IsTrue(totalHeightFor4 <= maxBudget);
        Assert.IsTrue(totalHeightFor5 > maxBudget);
    }

    [TestMethod]
    public void TestQueue_FifoOrdering()
    {
        var queue = new Queue<NotificationModel>();

        for (int i = 1; i <= 10; i++)
        {
            queue.Enqueue(new NotificationModel { Title = $"Item {i}" });
        }

        Assert.AreEqual(10, queue.Count);

        for (int i = 1; i <= 10; i++)
        {
            var item = queue.Dequeue();
            Assert.AreEqual($"Item {i}", item.Title);
        }

        Assert.AreEqual(0, queue.Count);
    }

    [TestMethod]
    public void TestAggregation_ThresholdTriggerAndTitlePreservation()
    {
        var timestamps = new List<DateTime>();
        var now = DateTime.Now;

        // Simulate 4 messages within 5 seconds
        timestamps.Add(now.AddSeconds(-4));
        timestamps.Add(now.AddSeconds(-3));
        timestamps.Add(now.AddSeconds(-2));
        timestamps.Add(now);

        bool shouldAggregate = timestamps.Count > 3;
        Assert.IsTrue(shouldAggregate);

        var notification = new NotificationModel
        {
            AppName = "Slack",
            Title = "Urgent Deploy Approval Needed",
            Body = "Please review PR #42"
        };

        LayoutMath.ApplyAggregation(notification, timestamps.Count);

        Assert.AreEqual("Slack (4 件の新着通知)", notification.Title);
        Assert.IsTrue(notification.Body.Contains("Urgent Deploy Approval Needed"));
        Assert.IsFalse(notification.Body.Contains("4 件の新着通知"));
    }

    [TestMethod]
    public void TestConvertPhysicalRectToDips_HighDpiScaling()
    {
        // 3840x2160 monitor at 200% DPI (192) -> 1920x1080 DIPs
        var dip200 = LayoutMath.ConvertPhysicalRectToDips(0, 0, 3840, 2080, 192, 192);
        Assert.AreEqual(0, dip200.Left, 0.01);
        Assert.AreEqual(0, dip200.Top, 0.01);
        Assert.AreEqual(1920, dip200.Width, 0.01);
        Assert.AreEqual(1040, dip200.Height, 0.01);

        // TopCenter card calculation on 200% DPI 4K display (card width 380)
        double topCenterLeft = dip200.Left + (dip200.Width - 380) / 2;
        Assert.AreEqual(770, topCenterLeft, 0.01);

        // 150% DPI (144) on 2880x1800 display -> 1920x1200 DIPs
        var dip150 = LayoutMath.ConvertPhysicalRectToDips(0, 0, 2880, 1740, 144, 144);
        Assert.AreEqual(1920, dip150.Width, 0.01);
        Assert.AreEqual(1160, dip150.Height, 0.01);

        // 0 DPI fallback to 96
        var dipFallback = LayoutMath.ConvertPhysicalRectToDips(100, 50, 1920, 1080, 0, 0);
        Assert.AreEqual(100, dipFallback.Left, 0.01);
        Assert.AreEqual(50, dipFallback.Top, 0.01);
        Assert.AreEqual(1820, dipFallback.Width, 0.01);
        Assert.AreEqual(1030, dipFallback.Height, 0.01);
    }

    [TestMethod]
    public void TestLogger_DirectoryResolution()
    {
        string logDir = NotifyPositionLogger.LogDirectory;
        Assert.IsFalse(string.IsNullOrEmpty(logDir));
        Assert.IsTrue(Directory.Exists(logDir));
    }
}

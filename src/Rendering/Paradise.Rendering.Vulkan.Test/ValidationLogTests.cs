using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>How the loader's and the layers' messages are logged, and which of them fail the next call.</summary>
public class ValidationLogTests
{
    private const string LayerManifest = @"C:\Steam\SteamOverlayVulkanLayer64.json";
    private const string OpenFailure = "loader_get_json: Failed to open JSON file ";

    [Test]
    public async Task a_layer_manifest_the_loader_cannot_open_is_a_warning()
    {
        var logger = new LevelLog();
        var log = Create(logger);
        log.Report(VkDebugUtilsMessageSeverityFlagsEXT.Error, VkDebugUtilsMessageTypeFlagsEXT.General, 0, OpenFailure + LayerManifest);

        await Assert.That(logger.Levels).IsEquivalentTo([LogLevel.Warning]);
        await Assert.That(log.ErrorCount).IsEqualTo(0);
        await Assert.That(log.DrainErrors()).IsEmpty();
    }

    [Test]
    [Arguments(OpenFailure + @"C:\Windows\System32\DriverStore\amd-vulkan64.json")]
    [Arguments("loader_get_json: Invalid JSON file " + LayerManifest + ".")]
    [Arguments("loader_icd_scan: Failed loading library associated with ICD JSON amdvlk64.dll. Ignoring this JSON")]
    [Arguments("terminator_CreateInstance: Found no drivers!")]
    public async Task any_other_loader_error_stays_an_error_that_fails_no_call(string message)
    {
        var logger = new LevelLog();
        var log = Create(logger);
        log.Report(VkDebugUtilsMessageSeverityFlagsEXT.Error, VkDebugUtilsMessageTypeFlagsEXT.General, 0, message);

        await Assert.That(logger.Levels).IsEquivalentTo([LogLevel.Error]);
        await Assert.That(log.ErrorCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("VUID-VkViewport-width-01770", VkDebugUtilsMessageTypeFlagsEXT.Validation)]
    [Arguments(OpenFailure + LayerManifest, VkDebugUtilsMessageTypeFlagsEXT.Validation)]
    [Arguments(OpenFailure + LayerManifest, VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation)]
    public async Task a_validation_error_is_an_error_and_is_queued_for_the_next_call(string message, VkDebugUtilsMessageTypeFlagsEXT types)
    {
        var logger = new LevelLog();
        var log = Create(logger);
        log.Report(VkDebugUtilsMessageSeverityFlagsEXT.Error, types, 1, message);

        await Assert.That(logger.Levels).IsEquivalentTo([LogLevel.Error]);
        await Assert.That(log.ErrorCount).IsEqualTo(1);
        await Assert.That(log.DrainErrors()).IsEquivalentTo([message]);
    }

    [Test]
    public async Task a_path_no_layer_is_registered_under_is_no_layer_manifest()
    {
        await Assert.That(LayerManifests.IsRegistered(@"C:\paradise-test\no-such-layer.json")).IsFalse();
    }

    private static ValidationLog Create(ILogger logger) => new(logger, static path => path == LayerManifest);

    private sealed class LevelLog : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}

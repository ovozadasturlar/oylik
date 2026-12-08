using Oylik.Data;
using Oylik.Data.Agent;

namespace Oylik.Core.Tests;

/// <summary>Bitta papka (agent.db) uchun faqat bitta agent jarayoni — nomli mutex.</summary>
public sealed class AgentLockTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "oylik-agentlock-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Agent_lock_is_single_per_folder_and_released_on_dispose()
    {
        var paths = new AppPaths(_root);
        var other = new AppPaths(Path.Combine(_root, "other"));
        AgentLock.IsHeld(paths).Should().BeFalse();
        using (var first = AgentLock.TryAcquire(paths))
        {
            first.Should().NotBeNull();
            AgentLock.IsHeld(paths).Should().BeTrue();
            AgentLock.TryAcquire(paths).Should().BeNull("shu papka uchun ikkinchi agent ishga tushmaydi");
            AgentLock.IsHeld(other).Should().BeFalse("boshqa OYLIK_HOME — boshqa mutex");
        }
        AgentLock.IsHeld(paths).Should().BeFalse();
        AgentLock.BaseName(paths).Should().StartWith("Oylik.TerminalPoller.");
    }

    /// <summary>0.3.4 A1: kompyuter bo'yicha qulf (haqiqiy nomli mutex; test nom maydoni — ishlab turgan agentga tegmaydi).</summary>
    [Fact]
    public void Machine_lock_is_single_per_computer_and_released_on_dispose()
    {
        var locks = new MachineLocks("Test." + Guid.NewGuid().ToString("N") + ".");
        locks.IsHeld(MachineLocks.Engine).Should().BeFalse();
        using (var engine = locks.TryAcquire(MachineLocks.Engine))
        {
            engine.Should().NotBeNull();
            locks.IsHeld(MachineLocks.Engine).Should().BeTrue();
            locks.TryAcquire(MachineLocks.Engine).Should().BeNull("ikkinchi dvigatel yo'q");
            locks.IsHeld(MachineLocks.Tray).Should().BeFalse("tray — alohida qulf");
            using var tray = locks.TryAcquire(MachineLocks.Tray);
            tray.Should().NotBeNull();
        }
        locks.IsHeld(MachineLocks.Engine).Should().BeFalse("jarayon (yoki Dispose) tugadi — bo'shadi");
        MachineLocks.Engine.Should().NotContain("TerminalPoller", "papka xeshi yo'q");
    }
}

namespace TeamsChannelSync.Tests;

/// <summary>Every temp folder a test makes comes from TestTemp, so the run's folder holds it and goes with it.</summary>
public class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
}

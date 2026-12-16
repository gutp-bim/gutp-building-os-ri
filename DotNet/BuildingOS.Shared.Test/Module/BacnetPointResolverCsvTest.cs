using BuildingOS.Shared.Module;

namespace BuildingOS.Shared.Test.Module;

/// <summary>
/// Pins how bacnet-point-map.csv is read (comma-separated, header row skipped, columns 1–7 mapped), so the
/// TinyCsvParser 2 → 3 upgrade (#675) cannot change it unnoticed.
/// </summary>
public class BacnetPointResolverCsvTest
{
    private const string Header = "No,DeviceIdBacnet,InstanceNoBacnet,Name,ObjectTypeBacnet,PointId,PointName,PointSpecification";

    [Fact]
    public void ParsesRows_SkippingTheHeader()
    {
        var csv = $"{Header}\n1,DEV-1,3,AHU-1 SA Temp,analogInput,PT-001,給気温度,degC\n2,DEV-1,7,AHU-1 Fan,binaryOutput,PT-002,ファン発停,onoff\n";

        var rows = BacnetPointResolver.ParseCsvContent(csv);

        Assert.Equal(2, rows.Length);
        var first = rows[0];
        Assert.Equal("DEV-1", first.DeviceIdBacnet);
        Assert.Equal(3, first.InstanceNoBacnet);
        Assert.Equal("AHU-1 SA Temp", first.Name);
        Assert.Equal("analogInput", first.ObjectTypeBacnet);
        Assert.Equal("PT-001", first.PointId);
        Assert.Equal("給気温度", first.PointName);
        Assert.Equal("degC", first.PointSpecification);
        Assert.Equal(("PT-002", 7, "onoff"), (rows[1].PointId, rows[1].InstanceNoBacnet, rows[1].PointSpecification));
    }

    [Fact]
    public void ParsesTheLastRow_WithoutATrailingNewline()
    {
        var rows = BacnetPointResolver.ParseCsvContent($"{Header}\n1,DEV-9,12,Name,analogValue,PT-009,P,S");

        Assert.Equal("PT-009", Assert.Single(rows).PointId);
    }

    [Fact]
    public void SkipsRowsThatCannotBeMapped()
    {
        // InstanceNoBacnet is an int: a row with text there is dropped, not returned as null.
        var rows = BacnetPointResolver.ParseCsvContent($"{Header}\n1,DEV-1,abc,N,analogInput,PT-BAD,P,S\n2,DEV-1,4,N,analogInput,PT-OK,P,S\n");

        Assert.Equal("PT-OK", Assert.Single(rows).PointId);
    }

    [Fact]
    public void AcceptsCrLfLineEndings()
    {
        var rows = BacnetPointResolver.ParseCsvContent($"{Header}\r\n1,DEV-1,3,N,analogInput,PT-001,P,degC\r\n");

        Assert.Equal("degC", Assert.Single(rows).PointSpecification);
    }
}

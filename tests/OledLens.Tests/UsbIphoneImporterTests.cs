using OledLens.Services;
using Xunit;

namespace OledLens.Tests;

public class UsbIphoneImporterTests
{
    [Fact]
    public void SelectUnseenKeys_ReturnsOnlyNewlyAddedPhotosCaseInsensitively()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "202612__/IMG_1001.JPG",
            "202612__/IMG_1002.HEIC"
        };

        string[] current =
        [
            "202612__/img_1001.jpg",
            "202612__/IMG_1002.HEIC",
            "202612__/IMG_1003.JPG",
            "202612__/IMG_1004.PNG"
        ];

        IReadOnlyList<string> unseen = UsbIphoneImporter.SelectUnseenKeys(current, seen);

        Assert.Equal(2, unseen.Count);
        Assert.Equal("202612__/IMG_1003.JPG", unseen[0]);
        Assert.Equal("202612__/IMG_1004.PNG", unseen[1]);
    }
}

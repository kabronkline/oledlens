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

    [Fact]
    public void ComparePhotoNames_SortsModernIosFoldersAndSequenceNumbersChronologically()
    {
        string[] folders = ["201211_a", "202612_a", "202304_a", "202512_a"];
        Array.Sort(folders, UsbIphoneImporter.ComparePhotoNames);
        Assert.Equal(["201211_a", "202304_a", "202512_a", "202612_a"], folders);

        string[] files = ["IMG_7448.HEIC", "IMG_7419.PNG", "IMG_999.JPG", "IMG_7450.JPG"];
        Array.Sort(files, UsbIphoneImporter.ComparePhotoNames);
        Assert.Equal(["IMG_999.JPG", "IMG_7419.PNG", "IMG_7448.HEIC", "IMG_7450.JPG"], files);
    }
}

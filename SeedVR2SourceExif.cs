using System.Buffers.Binary;
using System.IO;
using System.Linq;
using ImageMagick;
using SwarmUI.Utils;

namespace SeedVR2Upscaler;

/// <summary>Helpers to carry over the EXIF tags of a source image into the saved JPEG of its upscale.</summary>
public static class SeedVR2SourceExif
{
    /// <summary>Tags that are never copied from the source, because they describe its pixel data or file rather than how the photo was taken.</summary>
    /// <remarks>
    /// ComfyUI applies the source's orientation when it loads the image, so copying that tag would make viewers rotate the output a second time.
    /// The source's thumbnail doesn't need any handling, as <see cref="ExifProfile"/> doesn't write one.
    /// </remarks>
    private static readonly HashSet<ExifTag> SourceOnlyTags =
    [
        ExifTag.Orientation, ExifTag.PixelXDimension, ExifTag.PixelYDimension, ExifTag.ImageWidth, ExifTag.ImageLength,
        ExifTag.JPEGInterchangeFormat, ExifTag.JPEGInterchangeFormatLength,
        // Positions and densities in source pixels, which the upscale and the applied orientation change
        ExifTag.SubjectArea, ExifTag.SubjectLocation, ExifTag.FocalPlaneXResolution, ExifTag.FocalPlaneYResolution, ExifTag.FocalPlaneResolutionUnit,
        // How the pixels are stored
        ExifTag.BitsPerSample, ExifTag.SamplesPerPixel, ExifTag.Compression, ExifTag.PhotometricInterpretation, ExifTag.PlanarConfiguration,
        ExifTag.YCbCrSubsampling, ExifTag.YCbCrPositioning, ExifTag.RowsPerStrip, ExifTag.StripOffsets, ExifTag.StripByteCounts,
        ExifTag.TileWidth, ExifTag.TileLength, ExifTag.TileOffsets, ExifTag.TileByteCounts, ExifTag.FreeOffsets, ExifTag.FreeByteCounts,
        ExifTag.JPEGProc, ExifTag.JPEGRestartInterval, ExifTag.JPEGLosslessPredictors, ExifTag.JPEGPointTransforms,
        ExifTag.JPEGQTables, ExifTag.JPEGDCTables, ExifTag.JPEGACTables,
        // What color space the pixels are in. The output doesn't get the source's color profile, and color correction converts it to sRGB.
        ExifTag.ColorSpace, ExifTag.WhitePoint, ExifTag.PrimaryChromaticities, ExifTag.TransferFunction,
        ExifTag.YCbCrCoefficients, ExifTag.ReferenceBlackWhite,
        // The output has its own values for these, or intentionally none, see Merge
        ExifTag.UserComment, ExifTag.XResolution, ExifTag.YResolution, ExifTag.ResolutionUnit
    ];

    /// <summary>Tags that can identify a person or a device, other than GPS ones, see <see cref="IsPrivate"/>.</summary>
    private static readonly HashSet<ExifTag> IdentifyingTags =
    [
        ExifTag.OwnerName, ExifTag.Artist, ExifTag.Copyright, ExifTag.XPAuthor, ExifTag.HostComputer,
        ExifTag.SerialNumber, ExifTag.LensSerialNumber, ExifTag.ImageUniqueID, ExifTag.ImageID,
        // These have contents of their own, which often include any of the above
        ExifTag.MakerNote, ExifTag.XMP, ExifTag.ImageSourceData
    ];

    /// <summary>The most data that fits into a JPEG segment: its 16-bit length field also counts its own 2 bytes.</summary>
    private const int MaxSegmentData = ushort.MaxValue - 2;

    /// <summary>Returns true if a tag points to a block of tags that <see cref="ExifProfile"/> doesn't read. It copies just the pointer, which is then invalid.</summary>
    /// <param name="tag">The tag to check.</param>
    private static bool IsUnsupportedPointer(ExifTag tag)
    {
        return (ushort)tag is 0xA005 or 0x014A; // Interoperability IFD, SubIFDs
    }

    /// <summary>Returns true if a tag holds a location, or can identify a person or a device.</summary>
    /// <param name="tag">The tag to check.</param>
    private static bool IsPrivate(ExifTag tag)
    {
        // Tags that Magick has no name for are included because there is no telling what they contain, eg 'Photographer' from EXIF 3.0.
        // It returns their number as the name, other than for 0xFFFF, which it calls 'Unknown'.
        return tag.Ifd == ExifIfds.Gps || IdentifyingTags.Contains(tag) || char.IsAsciiDigit(tag.ToString()[0]) || (ushort)tag == (ushort)ExifTagValue.Unknown;
    }

    /// <summary>Gets the tags of a source image that should be copied to its upscale.</summary>
    /// <param name="sourceExif">The source image's EXIF profile. This gets modified.</param>
    /// <param name="keepPrivate">Whether to keep GPS and identifying tags.</param>
    /// <returns>The serialized profile, or null if there is nothing to copy.</returns>
    public static byte[] Filter(IExifProfile sourceExif, bool keepPrivate)
    {
        foreach (IExifValue value in sourceExif.Values.ToArray())
        {
            if (SourceOnlyTags.Contains(value.Tag) || IsUnsupportedPointer(value.Tag) || (!keepPrivate && IsPrivate(value.Tag)))
            {
                sourceExif.RemoveValue(value.Tag);
            }
        }
        return sourceExif.Values.Count == 0 ? null : sourceExif.ToByteArray();
    }

    /// <summary>Adds source tags to the EXIF data of a JPEG file. Everything else in the file is copied as it is, so the image is not re-encoded.</summary>
    /// <param name="jpeg">The content of the JPEG file.</param>
    /// <param name="sourceExif">The source tags, from <see cref="Filter"/>.</param>
    /// <returns>The new file content, or null if the EXIF data that is already in the file leaves no room for more.</returns>
    public static byte[] AddToJpeg(byte[] jpeg, byte[] sourceExif)
    {
        if (!jpeg.AsSpan().StartsWith<byte>([0xFF, 0xD8]))
        {
            throw new InvalidDataException("The file is not a JPEG.");
        }
        // EXIF data goes to the start of the file, but a JFIF header (APP0) has to be before it.
        int exifStart = 2, exifEnd = 2;
        byte[] outputExif = null;
        for (int pos = 2; outputExif is null;)
        {
            // A marker may have any number of 0xFF fill bytes before it. Those count as part of its segment here.
            int segmentStart = pos;
            while (pos + 1 < jpeg.Length && jpeg[pos] == 0xFF && jpeg[pos + 1] == 0xFF)
            {
                pos++;
            }
            if (pos + 4 > jpeg.Length || jpeg[pos] != 0xFF)
            {
                throw new InvalidDataException("The JPEG has an invalid header.");
            }
            byte marker = jpeg[pos + 1];
            if (marker == 0xDA) // Start of the image data
            {
                break;
            }
            int end = pos + 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(pos + 2, 2));
            if (end > jpeg.Length)
            {
                throw new InvalidDataException("The JPEG has an invalid header.");
            }
            if (marker == 0xE0 && segmentStart == exifStart)
            {
                exifStart = exifEnd = end;
            }
            else if (marker == 0xE1 && jpeg.AsSpan(pos + 4, end - pos - 4).StartsWith("Exif\0\0"u8))
            {
                (exifStart, exifEnd) = (segmentStart, end);
                outputExif = jpeg[(pos + 4)..end];
            }
            pos = end;
        }
        byte[] merged = Merge(sourceExif, outputExif);
        if (merged is null)
        {
            return null;
        }
        byte[] header = [0xFF, 0xE1, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)(merged.Length + 2));
        return [.. jpeg.AsSpan(0, exifStart), .. header, .. merged, .. jpeg.AsSpan(exifEnd)];
    }

    /// <summary>Combines source tags with the ones SwarmUI wrote into the output: the generation metadata, and the resolution if the user has set a DPI.
    /// If that is too large for a JPEG segment, source tags are left out, largest first.</summary>
    /// <param name="sourceExif">The source tags, from <see cref="Filter"/>.</param>
    /// <param name="outputExif">The EXIF data of the output, or null if it has none.</param>
    /// <returns>The serialized profile, or null if there is no room for any source tags.</returns>
    private static byte[] Merge(byte[] sourceExif, byte[] outputExif)
    {
        ExifProfile merged = new(sourceExif);
        HashSet<ExifTag> outputTags = [];
        if (outputExif is not null)
        {
            ExifProfile output = new(outputExif);
            if (output.InvalidTags.Count > 0)
            {
                return null; // Incomplete, so its tags can't be moved into a new profile without losing some.
            }
            void keep<T>(ExifTag<T> tag)
            {
                if (output.GetValue(tag) is IExifValue<T> value)
                {
                    merged.SetValue(tag, value.Value);
                    outputTags.Add(tag);
                }
            }
            // This is copied as raw bytes, so its character-code header and byte order survive unchanged.
            keep(ExifTag.UserComment);
            keep(ExifTag.XResolution);
            keep(ExifTag.YResolution);
            keep(ExifTag.ResolutionUnit);
        }
        byte[] result = merged.ToByteArray();
        List<ExifTag> dropped = [];
        while (result.Length > MaxSegmentData)
        {
            // An approximate size is enough to find the tag that is the problem, usually MakerNote.
            IExifValue largest = merged.Values.Where(v => !outputTags.Contains(v.Tag)).MaxBy(v => v.GetValue() is Array array ? array.Length : $"{v.GetValue()}".Length);
            if (largest is null)
            {
                return null;
            }
            merged.RemoveValue(largest.Tag);
            dropped.Add(largest.Tag);
            result = merged.ToByteArray();
        }
        if (merged.Values.Count == outputTags.Count)
        {
            return null;
        }
        if (dropped.Count > 0)
        {
            Logs.Warning($"SeedVR2 EXIF: Left out {dropped.Count} source tag(s) that don't fit into the output's EXIF data: {string.Join(", ", dropped)}");
        }
        return result;
    }
}

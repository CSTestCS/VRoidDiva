using MikuMikuLibrary.Archives;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;
using MikuMikuLibrary.Textures;
using System.IO.Compression;
using VRoidDiva.Convert;
using VRoidDiva.Mod;
using Xunit;

namespace VRoidDiva.Tests;

public class ModuleImageTests
{
    private static ModuleImage.Template Template() => new()
    {
        StockSetName = "SPR_SEL_MD000CMN",
        StockToken = "MD000",
        ThreeDigits = true,
        FarcDirectory = "rom/2d",
        SprDbPath = "rom/2d/spr_db.bin",
        StockFileName = "spr_sel_md000cmn.bin",
        SpriteNameInSet = "MD_IMG",
        DbSpriteName = "SPR_SEL_MD000CMN_MD_IMG",
        DbTextureName = "SPRTEX_SEL_MD000CMN_MERGE_BC5COMP_0",
        Width = 250,
        Height = 350,
        Mode = ResolutionMode.HDTV720,
        Format = BinaryFormat.FT,
        Endianness = Endianness.Little
    };

    /// <summary>A 100 x 200 PNG: top half red, bottom half blue.</summary>
    private static byte[] TwoColourPng()
    {
        const int w = 100, h = 200;
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            pixels[i] = (byte)(y < h / 2 ? 255 : 0);
            pixels[i + 2] = (byte)(y < h / 2 ? 0 : 255);
            pixels[i + 3] = 255;
        }

        return Png(pixels, w, h);
    }

    /// <summary>Minimal RGBA PNG encoder (filter 0 rows, zlib), enough for test images.</summary>
    private static byte[] Png(byte[] rgba, int w, int h)
    {
        var raw = new MemoryStream();
        for (int y = 0; y < h; y++)
        {
            raw.WriteByte(0);
            raw.Write(rgba, y * w * 4, w * 4);
        }

        var z = new MemoryStream();
        using (var zlib = new ZLibStream(z, CompressionLevel.Fastest, true))
            raw.WriteTo(zlib);

        var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        void Chunk(string type, byte[] data)
        {
            var be = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(be, data.Length);
            png.Write(be);
            var body = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            png.Write(body);
            uint crc = 0xFFFFFFFF;
            foreach (byte b in body)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(be, ~crc);
            png.Write(be);
        }

        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), h);
        header[8] = 8;  // bit depth
        header[9] = 6;  // RGBA
        Chunk("IHDR", header);
        Chunk("IDAT", z.ToArray());
        Chunk("IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    [Fact]
    public void FitIntoKeepsTheAspectRatioOnATransparentCanvas()
    {
        var image = RgbaImage.Decode(TwoColourPng()); // 1:2
        var fitted = image.FitInto(250, 350); // 175 x 350 centred
        Assert.Equal(250, fitted.Width);
        Assert.Equal(350, fitted.Height);

        byte Alpha(int x, int y) => fitted.Pixels[(y * 250 + x) * 4 + 3];
        byte Red(int x, int y) => fitted.Pixels[(y * 250 + x) * 4];
        Assert.Equal(0, Alpha(5, 175));     // left margin
        Assert.Equal(0, Alpha(244, 175));   // right margin
        Assert.Equal(255, Alpha(125, 10));  // image
        Assert.Equal(255, Red(125, 10));    // top stays red
        Assert.Equal(0, Red(125, 340));     // bottom stays blue
    }

    [Fact]
    public void WritesASpriteSetTheGameCanLookUpByName()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string png = Path.Combine(dir, "2B.png");
            File.WriteAllBytes(png, TwoColourPng());
            var files = new List<string>();
            var info = ModuleImage.Write(dir, png, 661, Template(), 4001, 90001, 90002, files, null);

            Assert.NotNull(info);
            Assert.Equal("SPR_SEL_MD661CMN", info.SetName);
            Assert.Equal("spr_sel_md661cmn.bin", info.FileName);
            Assert.Equal("SPR_SEL_MD661CMN_MD_IMG", info.SpriteName);
            Assert.Equal("SPRTEX_SEL_MD661CMN_MERGE_BC5COMP_0", info.TextureName);
            Assert.Equal("rom/2d/mod_spr_db.bin", info.SprDbPath);
            Assert.Equal(new[] { "rom/2d/spr_sel_md661cmn.farc" }, files);

            // The archive holds the sprite set under the database's file name.
            using var farc = BinaryFile.Load<FarcArchive>(Path.Combine(dir, files[0]));
            Assert.Contains("spr_sel_md661cmn.bin", farc.FileNames);
            var memory = new MemoryStream();
            using (var entry = farc.Open("spr_sel_md661cmn.bin", EntryStreamMode.MemoryStream))
                entry.CopyTo(memory);
            memory.Position = 0;
            var set = BinaryFile.Load<SpriteSet>(memory);

            var sprite = Assert.Single(set.Sprites);
            Assert.Equal("MD_IMG", sprite.Name);
            Assert.Equal(ResolutionMode.HDTV720, sprite.ResolutionMode);
            Assert.Equal((0f, 0f, 250f, 350f), (sprite.X, sprite.Y, sprite.Width, sprite.Height));

            var texture = Assert.Single(set.TextureSet.Textures);
            Assert.Equal((252, 352), (texture.Width, texture.Height)); // whole 4x4 blocks
            Assert.Equal(1, texture.MipMapCount);
            Assert.Equal(250f / 252, sprite.RectangleEnd.X, 5);
            Assert.Equal(350f / 352, sprite.RectangleEnd.Y, 5);

            // Stored upside down: the first block row is the bottom of the picture (blue),
            // and the block row holding the picture's top (red) comes last.
            Assert.Equal(TextureFormat.DXT5, texture.Format); // transparent margins
            var data = texture[0].Data;
            int blocksPerRow = texture.Width / 4;
            (int R, int B) BlockColour(int bx, int by)
            {
                int o = (by * blocksPerRow + bx) * 16 + 8; // after the alpha half
                int c = data[o] | data[o + 1] << 8;
                return ((c >> 11) & 31, c & 31);
            }

            int middle = 125 / 4;
            Assert.True(BlockColour(middle, 2).B > 25 && BlockColour(middle, 2).R < 5, "bottom is not blue");
            Assert.True(BlockColour(middle, 350 / 4 - 1).R > 25 && BlockColour(middle, 350 / 4 - 1).B < 5, "top is not red");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SpriteDatabaseListsEveryImageAndReadsBack()
    {
        string path = Path.Combine(Path.GetTempPath(), "vroiddiva-test-" + Guid.NewGuid().ToString("N"), "mod_spr_db.bin");
        try
        {
            ModuleImage.WriteDatabase(path, new[]
            {
                new ModuleImageInfo { SetId = 4001, SetName = "SPR_SEL_MD661CMN", FileName = "spr_sel_md661cmn.bin", SpriteId = 90001,
                    SpriteName = "SPR_SEL_MD661CMN_MD_IMG", TextureId = 90002, TextureName = "SPRTEX_SEL_MD661CMN_0" },
                new ModuleImageInfo { SetId = 4002, SetName = "SPR_SEL_MD662CMN", FileName = "spr_sel_md662cmn.bin", SpriteId = 90003,
                    SpriteName = "SPR_SEL_MD662CMN_MD_IMG", TextureId = 90004, TextureName = "SPRTEX_SEL_MD662CMN_0" }
            });

            var database = BinaryFile.Load<SpriteDatabase>(path);
            Assert.Equal(2, database.SpriteSets.Count);
            var set = database.SpriteSets[1];
            Assert.Equal((4002u, "SPR_SEL_MD662CMN", "spr_sel_md662cmn.bin"), (set.Id, set.Name, set.FileName));
            Assert.Equal((90003u, "SPR_SEL_MD662CMN_MD_IMG", (ushort)0), (set.Sprites[0].Id, set.Sprites[0].Name, set.Sprites[0].Index));
            Assert.Equal((90004u, "SPRTEX_SEL_MD662CMN_0"), (set.Textures[0].Id, set.Textures[0].Name));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void SpriteIdsStayClearOfTheGamesAndAreKeptOnReconversion()
    {
        var ids = new IdAllocator();
        var stock = new SpriteDatabase();
        var set = new SpriteSetInfo { Id = 3000, Name = "SPR_SEL_MD000CMN", FileName = "spr_sel_md000cmn.bin" };
        set.Sprites.Add(new SpriteInfo { Id = 70000, Name = "SPR_SEL_MD000CMN_MD_IMG" });
        set.Textures.Add(new SpriteTextureInfo { Id = 70001, Name = "SPRTEX_0" });
        stock.SpriteSets.Add(set);
        ids.AddSpriteDatabase(stock, true);

        Assert.Equal(3001, ids.TakeSpriteSet());
        int sprite = ids.TakeSprite(), texture = ids.TakeSprite();
        Assert.Equal((70002, 70003), (sprite, texture));

        var previous = new ModuleImageInfo { SetId = 3001, SpriteId = 70002, TextureId = 70003 };
        Assert.False(ids.AreSpriteIdsFree(previous)); // taken above
        var fresh = new IdAllocator();
        fresh.AddSpriteDatabase(stock, true);
        Assert.True(fresh.AreSpriteIdsFree(previous));
    }
}

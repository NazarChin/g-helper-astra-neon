using System.Runtime.InteropServices;
using System.Text;

namespace GHelper.USB;

// All COM references and the immediate context belong to the capture thread.
internal sealed unsafe class DxgiCapture : IDisposable
{
    private const int NotFound = unchecked((int)0x887A0002);
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const uint Rgba8 = 28, Bgra8 = 87;
    private const int Width = 20, Height = 10;

    private static readonly Guid Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private nint device, context, duplication, reduced, staging;
    private Rectangle crop;
    private uint format;
    public string Description { get; private set; } = "";

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint levels, uint count, uint sdkVersion, out nint device, out uint level, out nint context);

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(byte* data, nuint size, nint name, nint defines, nint include,
        string entry, string profile, uint flags, uint effects, out nint code, nint errors);

    // Native layouts from dxgi.h, dxgi1_2.h and d3d11.h (default Windows packing).
    private struct AdapterDesc
    {
        public fixed char Description[128];
        public uint Vendor, Device, Subsystem, Revision;
        public nuint VideoMemory, SystemMemory, SharedMemory;
        public long Luid;
        public uint Flags;
    }

    private struct OutputDesc
    {
        public fixed char Name[32];
        public int Left, Top, Right, Bottom, Attached, Rotation;
        public nint Monitor;
    }

    private struct FrameInfo
    {
        public long LastPresentTime, LastMouseUpdateTime;
        public uint AccumulatedFrames, RectsCoalesced, ProtectedContent;
        public int PointerX, PointerY, Visible;
        public uint MetadataSize, PointerShapeSize;
    }

    private struct TextureDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public uint Usage, BindFlags, CpuAccess, MiscFlags;
    }

    private struct Mapped { public byte* Data; public uint RowPitch, DepthPitch; }

    private static nint* VTable(nint obj) => *(nint**)obj;
    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr, -1);

    private static nint Query(nint obj, Guid iid)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTable(obj)[0])(obj, &iid, &result));
        return result;
    }

    private static void Release(ref nint obj)
    {
        if (obj == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)VTable(obj)[2])(obj);
        obj = 0;
    }

    public DxgiCapture(Screen screen)
    {
        Check(CreateDXGIFactory1(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), out nint factory));
        try
        {
            // EnumAdapters1 / EnumOutputs. Adapter zero may own only the internal panel.
            for (uint i = 0; ; i++)
            {
                nint adapter;
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(factory)[12])(factory, i, &adapter);
                if (hr == NotFound) break;
                Check(hr);
                try
                {
                    for (uint j = 0; ; j++)
                    {
                        nint output;
                        hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)VTable(adapter)[7])(adapter, j, &output);
                        // Some virtual adapters expose no usable output enumeration.
                        if (hr < 0) break;
                        try
                        {
                            OutputDesc desc;
                            if (((delegate* unmanaged[Stdcall]<nint, OutputDesc*, int>)VTable(output)[7])(output, &desc) < 0
                                || desc.Attached == 0 || !screen.DeviceName.Equals(new string(desc.Name), StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (desc.Rotation > 1 || screen.Bounds != Rectangle.FromLTRB(desc.Left, desc.Top, desc.Right, desc.Bottom))
                                throw new NotSupportedException("Rotated or scaled desktop");

                            AdapterDesc info;
                            Check(((delegate* unmanaged[Stdcall]<nint, AdapterDesc*, int>)VTable(adapter)[10])(adapter, &info));
                            Description = $"{new string(info.Description)} {screen.DeviceName} {screen.Bounds.Width}x{screen.Bounds.Height}";
                            Initialize(adapter, output, screen);
                            return;
                        }
                        finally { Release(ref output); }
                    }
                }
                finally { Release(ref adapter); }
            }
            throw new NotSupportedException($"No DXGI output for {screen.DeviceName}");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { Release(ref factory); }
    }

    private void Initialize(nint adapter, nint output, Screen screen)
    {
        // D3D_DRIVER_TYPE_UNKNOWN on the adapter that owns this exact output.
        Check(D3D11CreateDevice(adapter, 0, 0, 0, 0, 0, 7, out device, out uint level, out context));
        if (level < 0xb000) throw new NotSupportedException("D3D feature level below 11");

        nint output1 = Query(output, new Guid("00cddea8-939b-4b83-a340-a685226666cc"));
        try
        {
            nint dup;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)VTable(output1)[22])(output1, device, &dup));
            duplication = dup;
        }
        finally { Release(ref output1); }

        crop = AmbientSampler.ContentArea(screen);
        crop.Offset(-screen.Bounds.X, -screen.Bounds.Y);
    }

    private nint CreateTexture(uint width, uint height, uint pixelFormat, uint bind)
    {
        TextureDesc desc = new()
        {
            Width = width, Height = height, Format = pixelFormat, MipLevels = 1, ArraySize = 1, SampleCount = 1,
            BindFlags = bind, Usage = bind == 0 ? 3u : 0, CpuAccess = bind == 0 ? 0x20000u : 0 // staging, CPU read
        };
        nint texture;
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDesc*, nint, nint*, int>)VTable(device)[5])(device, &desc, 0, &texture));
        return texture;
    }

    // Average 64 evenly spaced samples per cell. Only 800 bytes of pixels cross back to the CPU.
    private string Shader => $$"""
        Texture2D<float4> desktop : register(t0);
        RWTexture2D<unorm float4> grid : register(u0);
        [numthreads(5,5,1)]
        void main(uint3 id : SV_DispatchThreadID) {
            uint cols, rows;
            grid.GetDimensions(cols, rows);
            float2 stepSize = float2({{crop.Width}},{{crop.Height}}) / (float2(cols,rows) * 8);
            float3 sum = 0;
            [unroll] for (int y=0; y<8; ++y)
                [unroll] for (int x=0; x<8; ++x) {
                    int2 p = int2({{crop.Left}},{{crop.Top}}) + (id.xy * 8 + float2(x+0.5,y+0.5)) * stepSize;
                    sum += desktop.Load(int3(p,0)).rgb;
                }
            grid[id.xy] = float4(sum / 64, 1);
        }
        """;

    private void CreatePipeline(TextureDesc desc)
    {
        if (desc.Format is not (Bgra8 or Rgba8) || (desc.BindFlags & 8) == 0)
            throw new NotSupportedException($"DXGI format {desc.Format}, bind flags {desc.BindFlags}");

        reduced = CreateTexture(Width, Height, Rgba8, 0x80); // D3D11_BIND_UNORDERED_ACCESS
        staging = CreateTexture(Width, Height, Rgba8, 0);

        nint code = 0, shader = 0, uav = 0;
        try
        {
            byte[] source = Encoding.ASCII.GetBytes(Shader);
            fixed (byte* bytes = source)
                Check(D3DCompile(bytes, (nuint)source.Length, 0, 0, 0, "main", "cs_5_0", 0, 0, out code, 0));
            void* data = ((delegate* unmanaged[Stdcall]<nint, void*>)VTable(code)[3])(code);
            nuint size = ((delegate* unmanaged[Stdcall]<nint, nuint>)VTable(code)[4])(code);
            var dev = VTable(device);
            Check(((delegate* unmanaged[Stdcall]<nint, void*, nuint, nint, nint*, int>)dev[18])(device, data, size, 0, &shader));
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)dev[8])(device, reduced, 0, &uav));

            // CSSetShader and CSSetUnorderedAccessViews retain their own references.
            var ctx = VTable(context);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)ctx[69])(context, shader, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, nint, void>)ctx[68])(context, 0, 1, &uav, 0);
            format = desc.Format;
        }
        finally
        {
            Release(ref uav);
            Release(ref shader);
            Release(ref code);
        }
    }

    public bool Capture(uint timeout, AmbientSampler sampler, Color[] colors)
    {
        FrameInfo info;
        nint resource;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, FrameInfo*, nint*, int>)VTable(duplication)[8])
            (duplication, timeout, &info, &resource);
        if (hr == WaitTimeout) return false;
        Check(hr);

        nint texture = 0, srv = 0;
        try
        {
            if (info.LastPresentTime == 0 && reduced != 0) return false; // pointer-only frame
            texture = Query(resource, Texture2D);
            TextureDesc desc;
            ((delegate* unmanaged[Stdcall]<nint, TextureDesc*, void>)VTable(texture)[10])(texture, &desc);
            if (reduced == 0) CreatePipeline(desc);
            if (desc.Format != format || desc.Width < crop.Right || desc.Height < crop.Bottom)
                throw new InvalidOperationException("Desktop surface changed");

            var ctx = VTable(context);
            // Bind the acquired desktop directly. Unbind before releasing ownership of the frame.
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)VTable(device)[7])(device, texture, 0, &srv));
            var setSource = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)ctx[67];
            setSource(context, 0, 1, &srv);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)ctx[41])(context, Width / 5, Height / 5, 1);
            nint empty = 0;
            setSource(context, 0, 1, &empty);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)ctx[47])(context, staging, reduced);

            Mapped mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)ctx[14])
                (context, staging, 0, 1, 0, &mapped));
            try { sampler.Sample(mapped.Data, Width, Height, (int)mapped.RowPitch, false, colors); }
            finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)ctx[15])(context, staging, 0); }
            return true;
        }
        finally
        {
            Release(ref srv);
            Release(ref texture);
            Release(ref resource);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)VTable(duplication)[14])(duplication));
        }
    }

    public void Dispose()
    {
        Release(ref staging);
        Release(ref reduced);
        Release(ref duplication);
        Release(ref context);
        Release(ref device);
    }
}

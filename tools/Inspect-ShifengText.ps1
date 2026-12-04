#Requires -Version 7.0
param(
    [string] $GameRoot,
    [Parameter(Mandatory)] [string] $ArchivePath,
    [string] $ToolsRoot = $PSScriptRoot
)

$ErrorActionPreference = 'Stop'
$game = & (Join-Path $PSScriptRoot 'Resolve-GameRoot.ps1') -GameRoot $GameRoot
$archive = (Resolve-Path -LiteralPath $ArchivePath).Path
$tools = (Resolve-Path -LiteralPath $ToolsRoot).Path
$scriptRoot = Join-Path $game 'DNFM_Data/StreamingAssets/script'
$pinnedFiles = [ordered]@{
    $archive = 'E4075A606AF5299CBD18F80A12685327CFAB67B4EA8210AE0825F7A6CE39B289'
    (Join-Path $scriptRoot 'script_compressed_kor_sh.bytes') = '905A3A3BC64CC5F3BCAF9AB175C788BD7E3135C14F4EE2323D4C3305374EE97F'
    (Join-Path $game 'GameAssembly.dll') = 'FD9574E4F2A7FAFBDFCEF5E3B45AFEDB2AA59A7F70A1F154061A8AD91FA1D97C'
    (Join-Path $game 'DNFM_Data/il2cpp_data/Metadata/global-metadata.dat') = 'E95A6D808A133593009628DA366C3F23C27ABF673F7793C65B5FC2C500A43877'
}
foreach ($entry in $pinnedFiles.GetEnumerator()) {
    if ((Get-FileHash -LiteralPath $entry.Key -Algorithm SHA256).Hash -ne $entry.Value) {
        throw "Unsupported sample or game build: $($entry.Key)"
    }
}

$decoder = Get-Content -LiteralPath (Join-Path $tools 'ScriptBlockReader.cs') -Raw
$textReader = Get-Content -LiteralPath (Join-Path $tools 'StrTable.cs') -Raw
$audit=@'
public static class DnfmTextDecodeTrial {
    static int F(byte[] v,int p,int n) => BitConverter.ToInt32(v,p+n);
    static byte[] ZipBytes(System.IO.Compression.ZipArchive z,string leaf) {
        foreach(var e in z.Entries) {
            if(e.Name!=leaf) continue;
            var b=new byte[(int)e.Length];
            using var s=e.Open();
            s.ReadExactly(b);
            return b;
        }
        throw new InvalidDataException(leaf);
    }
    public static void Run(string archive,string root) {
        using var zip=System.IO.Compression.ZipFile.OpenRead(archive);
        var groups=new System.Collections.Generic.Dictionary<int,string>{{1,"f959"},{2,"f7c3"},{14,"f0df"},{15,"f988"},{16,"f9b9"},{39,"f015"},{46,"f646"},{47,"f2b8"},{49,"fa8e"},{51,"f909"},{62,"ef37"},{64,"f574"}};
        var targets=new System.Collections.Generic.Dictionary<ulong,string>{{3581813010790274758UL,"skill.kor.str"},{12111912313159667006UL,"equipment.kor.str"},{14966726418525964176UL,"ui.kor.str"},{5203059195523347036UL,"string.chn.str"},{5303467793822069516UL,"handlingsword.skl"}};
        var old=ScriptBlockReader.Read(File.ReadAllBytes(Path.Combine(root,"script_compressed_kor_sh.bytes")));
        var index=ScriptBlockReader.Read(ZipBytes(zip,"f398"));
        string game=Path.GetFullPath(Path.Combine(root,"..","..",".."));
        string textMask=StrTable.ReadTextMask(File.ReadAllBytes(Path.Combine(game,"DNFM_Data","il2cpp_data","Metadata","global-metadata.dat")),File.ReadAllBytes(Path.Combine(game,"GameAssembly.dll")));
        var packs=new System.Collections.Generic.Dictionary<int,byte[]>();
        foreach(var pair in groups) packs[pair.Key]=ZipBytes(zip,pair.Value);
        // Derive candidate bytes from equal-length pairs at their absolute offset in each archive member.
        var masks=new System.Collections.Generic.Dictionary<int,short[]>();
        foreach(var g in groups.Keys) {
            masks[g]=new short[3161088];
            Array.Fill(masks[g],(short)-1);
        }
        var files=new System.Collections.Generic.Dictionary<int,FileStream>();
        var rows=new System.Collections.Generic.Dictionary<int,string>();
        try {
            int count=F(old,0,4);
            for(int i=0;i<count;i++) {
                int p=8+i*22, g=F(index,p,10), len=F(index,p,18);
                if(targets.TryGetValue(BitConverter.ToUInt64(old,p),out var key)) { rows[p]=key; continue; }
                if(F(old,p,10)==1 && F(old,p,14)==12041369 && F(old,p,18)==964867 && packs.ContainsKey(g)) { rows[p]="string.kor.str"; continue; }
                if(!masks.TryGetValue(g,out var mask) || len!=F(old,p,18)) continue;
                int dst=F(index,p,14), src=F(old,p,14), og=F(old,p,10);
                if(dst<0 || dst>mask.Length-len) continue;
                if(!files.TryGetValue(og,out var f)) {
                    var path=Path.Combine(root,$"script_compressed_kor_{og}_{og}_u_p.bytes");
                    if(!File.Exists(path)) continue;
                    files[og]=f=File.OpenRead(path);
                }
                f.Position=src;
                var block=new byte[len];
                f.ReadExactly(block);
                var sample=packs[g];
                for(int j=0;j<len;j++) mask[dst+j]=(short)(sample[dst+j]^block[j]);
            }
            if (rows.Count != targets.Count + 1)
                throw new InvalidDataException("One or more reference records are missing.");
            foreach(var row in rows) {
                int p=row.Key, g=F(index,p,10), start=F(index,p,14), len=F(index,p,18);
                int unknown=0, disagreements=0, firstGap=-1, maxGap=0, run=0;
                var unpacked=new byte[len];
                for(int i=0;i<len;i++) {
                    int votes=0, known=0, candidate=-1;
                    // Hold out the target member so the result is verified against other members.
                    foreach(var mask in masks) {
                        if(mask.Key==g) continue;
                        int value=mask.Value[start+i];
                        if(value<0) continue;
                        known++;
                        if(votes==0) { candidate=value; votes=1; }
                        else votes+=candidate==value?1:-1;
                    }
                    if(known==0) {
                        unknown++;
                        if(firstGap<0) firstGap=start+i;
                        maxGap=Math.Max(maxGap,++run);
                        continue;
                    }
                    run=0;
                    if(votes<known) disagreements++;
                    unpacked[i]=(byte)(packs[g][start+i]^candidate);
                }
                Console.WriteLine($"{row.Value} covered={len-unknown}/{len} disagreements={disagreements} firstGap={firstGap} maxGap={maxGap}");
                if(unknown!=0)
                    throw new InvalidDataException($"{row.Value}: incomplete mask coverage.");
                try {
                    var decoded=ScriptBlockReader.Read(unpacked);
                    int og=F(old,p,10), off=F(old,p,14), oldLen=F(old,p,18);
                    var oldBlock=new byte[oldLen];
                    using var official=File.OpenRead(Path.Combine(root,$"script_compressed_kor_{og}_{og}_u_p.bytes"));
                    official.Position=off;
                    official.ReadExactly(oldBlock);
                    var original=ScriptBlockReader.Read(oldBlock);
                    bool matchesOriginal = decoded.AsSpan().SequenceEqual(original);
                    if (row.Value == "string.chn.str" && !matchesOriginal)
                        throw new InvalidDataException("The unchanged Chinese table failed the byte-for-byte control.");
                    Console.WriteLine($"  LZ4 OK decoded={decoded.Length} matches original={matchesOriginal}");
                    if (!row.Value.EndsWith(".str",StringComparison.Ordinal)) continue;
                    var utf8=new System.Text.UTF8Encoding(false,true);
                    var a=StrTable.ReadPairs(utf8.GetString(StrTable.Transform(original,textMask)));
                    var b=StrTable.ReadPairs(utf8.GetString(StrTable.Transform(decoded,textMask)));
                    if (row.Value == "skill.kor.str" &&
                        (!b.TryGetValue("ms1_HandlingSword_name", out string skill) || skill != "\u4e07\u5251\u5f52\u5b97"))
                        throw new InvalidDataException("The recovered skill translation failed its control.");
                    if (row.Value == "string.kor.str" &&
                        (!b.TryGetValue("kUI_InventoryWindow_05", out string labelText) || labelText != "\u88c5\u5907"))
                        throw new InvalidDataException("The recovered inventory translation failed its control.");
                    int shared=0, changed=0, cjkChanged=0;
                    foreach(var kv in b) {
                        if(!a.TryGetValue(kv.Key,out var prev)) continue;
                        shared++;
                        if(kv.Value==prev) continue;
                        changed++;
                        if(System.Text.RegularExpressions.Regex.IsMatch(kv.Value,@"[\u4E00-\u9FFF]")) cjkChanged++;
                    }
                    Console.WriteLine($"  keys={a.Count}->{b.Count} shared={shared} changed={changed} changedContainsHan={cjkChanged}");
                    foreach(var label in new[]{"ms1_HandlingSword_name","kUI_InventoryWindow_05"}) {
                        if(a.TryGetValue(label,out var prev) && b.TryGetValue(label,out var next))
                            Console.WriteLine($"  {label}: {prev} -> {next}");
                    }
                } catch(Exception ex) when (ex is InvalidDataException || ex is System.Text.DecoderFallbackException) {
                    throw new InvalidDataException($"{row.Value}: {ex.Message}", ex);
                }
            }
        } finally { foreach(var f in files.Values) f.Dispose(); }
    }
}
'@
Add-Type -TypeDefinition ($textReader + [Environment]::NewLine + ($decoder -replace '(?m)^using [^;]+;\r?\n','') + [Environment]::NewLine + $audit)
[DnfmTextDecodeTrial]::Run($archive, $scriptRoot)

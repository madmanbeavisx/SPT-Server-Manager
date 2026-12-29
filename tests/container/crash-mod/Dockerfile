# Makes crash-mod.zip, old-mod.zip and late.dll against the SPT in our own image. Used by smoke.mjs, which only takes the files out.
ARG SPT_IMAGE=spt-server-manager:local
FROM ${SPT_IMAGE} AS spt

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
COPY --from=spt /opt/spt/SPTarkov.Server.Core.dll /opt/spt/SPTarkov.DI.dll /opt/spt/SemanticVersioning.dll /spt/
COPY crash-mod.csproj CrashMod.cs /src/
RUN dotnet build /src -c Release -o /built
RUN dotnet build /src -c Release -o /old -p:DefineConstants=OLD
RUN dotnet build /src -c Release -o /late -p:DefineConstants=LATE && cp /late/smoke-crash.dll /late.dll
RUN mkdir -p /zip-old/user/mods/smoke-old /zip/user/mods/smoke-crash \
    && cp /built/smoke-crash.dll /zip/user/mods/smoke-crash/ \
    && cp /old/smoke-crash.dll /zip-old/user/mods/smoke-old/ \
    && printf '<Project><Target Name="Zip"><ZipDirectory SourceDirectory="/zip" DestinationFile="/crash-mod.zip" /><ZipDirectory SourceDirectory="/zip-old" DestinationFile="/old-mod.zip" /></Target></Project>' > /zip.proj \
    && dotnet msbuild /zip.proj -t:Zip

FROM scratch
COPY --from=build /crash-mod.zip /old-mod.zip /old/smoke-crash.dll /late.dll /

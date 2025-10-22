# build
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY Strazh/ Strazh/
RUN dotnet publish Strazh/Strazh.csproj -c Release -o /out

# run  ← ランタイムではなく SDK を使う！（MSBuild/TFM解決のため）
FROM mcr.microsoft.com/dotnet/sdk:9.0
WORKDIR /app
COPY --from=build /out/ .
# （必要ならここで SDK 8 も追加インストールして共存させる）
ENTRYPOINT ["dotnet","Strazh.dll"]

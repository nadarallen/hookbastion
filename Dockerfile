FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/HookBastion.Core/HookBastion.Core.csproj src/HookBastion.Core/
COPY src/HookBastion.Data/HookBastion.Data.csproj src/HookBastion.Data/
COPY src/HookBastion.Web/HookBastion.Web.csproj src/HookBastion.Web/
RUN dotnet restore src/HookBastion.Web/HookBastion.Web.csproj

COPY src/ src/
RUN dotnet publish src/HookBastion.Web/HookBastion.Web.csproj \
    --no-restore \
    -c Release \
    -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

RUN mkdir -p /var/lib/hookbastion/keys && chown -R $APP_UID:$APP_UID /var/lib/hookbastion

COPY --from=build /app/publish ./

USER $APP_UID
ENTRYPOINT ["dotnet", "HookBastion.Web.dll"]

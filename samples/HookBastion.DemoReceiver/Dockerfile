FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/HookBastion.Core/HookBastion.Core.csproj src/HookBastion.Core/
COPY samples/HookBastion.DemoReceiver/HookBastion.DemoReceiver.csproj samples/HookBastion.DemoReceiver/
RUN dotnet restore samples/HookBastion.DemoReceiver/HookBastion.DemoReceiver.csproj

COPY src/HookBastion.Core/ src/HookBastion.Core/
COPY samples/HookBastion.DemoReceiver/ samples/HookBastion.DemoReceiver/
RUN dotnet publish samples/HookBastion.DemoReceiver/HookBastion.DemoReceiver.csproj \
    --no-restore \
    -c Release \
    -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

COPY --from=build /app/publish ./

USER $APP_UID
ENTRYPOINT ["dotnet", "HookBastion.DemoReceiver.dll"]

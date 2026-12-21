# M-VAVE → vMix Controller — Prototype 0.1

Первый технический прототип Windows-приложения.

## Что уже реализовано
- Перечисление MIDI IN и MIDI OUT устройств.
- Автоматический выбор устройства, в названии которого есть M-VAVE или SMC.
- Прослушивание MIDI-событий: Note On/Off, CC и другие сообщения.
- Подключение к локальному vMix HTTP API.
- Периодическое чтение XML-состояния vMix.
- Таблица входов с номером, названием, типом, muted и volume (если эти атрибуты отдаются текущей версией API).

## Сборка
Нужен Windows 10/11 x64 и .NET 8 SDK.

Откройте `MVaveVmixController.sln` в Visual Studio 2022 либо выполните:

```powershell
dotnet restore
dotnet build -c Release
dotnet publish .\MVaveVmixController\MVaveVmixController.csproj -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
```

EXE появится в:
`MVaveVmixController\bin\Release\net8.0-windows\win-x64\publish\`

## Проверка
1. Подключите M-VAVE по USB или Bluetooth MIDI.
2. Запустите приложение.
3. Нажмите «Обновить MIDI».
4. Выберите MIDI INPUT и нажмите «Старт MIDI INPUT».
5. Нажимайте пэды и смотрите журнал. Запишите номера нот и MIDI-канал.
6. В vMix включите Web Controller/API и проверьте адрес `http://127.0.0.1:8088/api/`.
7. Нажмите «Подключить» — список входов должен появиться в таблице.

## Важное про RGB
Подсветка SMC-PAD Pocket не управляется обычными Note On/CC. Для неё требуется отдельный протокол:
- USB: фирменный SysEx-сеанс, 7-bit упаковка и запись RGB-значения в конфигурацию устройства.
- Bluetooth: BLE GATT, сервис AE40, запись в AE41 и уведомления AE42.

Этот прототип пока не отправляет LED-команды. Сначала проверяем MIDI-маршрутизацию и XML vMix, затем добавляем LED-транспорт и редактор привязок.

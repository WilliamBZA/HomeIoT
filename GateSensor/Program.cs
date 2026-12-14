using nanoFramework.HomeAssistant;
using nanoFramework.M2Mqtt.Messages;
using Reliability;
using System;
using System.Device.Gpio;
using System.Text;
using System.Threading;

namespace GateSensor
{
    public class Program
    {
        private const int MqttPort = 1883;

        // Pins chosen for the ESP32-C3. The relays use IO4/IO5 because those pins have no pull
        // resistor and no power-up glitch, so nothing drives a relay while the chip boots.
        // Don't use IO2/8/9 (boot strapping), IO11-17 (flash), IO18/19 (USB) or IO20/21 (UART0).
        //
        // Field wiring runs over Cat6, one twisted pair per device.

        // Reed switches: the reed connects the pin to 3V3 (the pin has an internal pull-down).
        // Reeds have no polarity, so either colour of the pair can go on either side.

        // IO6: gate reed, Cat6 Blue + Blue-White pair.
        //      One side of the reed to IO6, the other side to 3V3.
        private const int GateOpenSensorReedPin = 6;

        // IO7: gate motor housing reed, Cat6 Green + Green-White pair.
        //      One side of the reed to IO7, the other side to 3V3.
        private const int GateMotorHousingReedPin = 7;

        private const int ReedDebounceMs = 150;

        // Relays: the IO pin drives the relay module's input; the Cat6 pair is on the relay contacts.
        // Relay module power:
        //      Red wire from the ESP32-C3's +5V pin to the relay module's VCC.
        //      Black wire from the ESP32-C3's GND to the relay module's GND.
        // The shared GND is what the IO signal is measured against, so the relays won't
        // switch reliably without it.

        // IO5: gate relay.
        //      Brown jumper from IO5 to the gate relay driver input.
        //      Cat6 Brown + Brown-White pair on the relay's COM and NO.
        private const int GateRelayPin = 5;

        // IO4: siren relay.
        //      Orange jumper from IO4 to the siren relay driver input.
        //      Cat6 Orange + Orange-White pair on the relay's COM and NO.
        private const int SirenRelayPin = 4;

        // For a high-level-trigger relay module (IO high energises the relay).
        // Swap these two values for a low-level-trigger module.
        private static readonly PinValue RelayOn = PinValue.High;
        private static readonly PinValue RelayOff = PinValue.Low;

        // The gate relay is a push trigger: switching it on closes the relay for this long,
        // then it switches itself off.
        private const int GateTriggerPulseMs = 1000;

        private static HomeAssistantClient _homeAssistant;
        private static HomeAssistantSwitch _gateSensor;
        private static HomeAssistantSwitch _gateMotorSensor;
        private static HomeAssistantSwitch _sirenSwitch;
        private static HomeAssistantSwitch _gateRelaySwitch;

        private static GpioPin _gateOpenDetectorReedSwitch;
        private static GpioPin _gateMotorHousingOpenReedSwitch;

        private static GpioPin _sirenRelay;
        private static GpioPin _gateRelay;
        private static bool _sirenOn;
        private static bool _gateRelayOn;

        private static readonly object GateRelayLock = new object();
        private static Timer _gateRelayOffTimer;

        public static void Main()
        {
            try
            {
                Console.WriteLine("GateSensor starting...");

                var gpio = new GpioController();

                // Relays first, so they are held off as early as possible after boot.
                InitializeRelays(gpio);
                InitializeHomeAssistantComponent();
                InitializeSensors(gpio);

                ReliabilityHarness.Configure(_homeAssistant, PublishAllState);
                ReliabilityHarness.Start(Secrets.WifiSsid, Secrets.WifiPassword);

                Console.WriteLine("GateSensor is running.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("Global exception: " + ex.Message);
                ReliabilityHarness.RebootByTimedDeepSleep("Unhandled exception in Main.");
            }

            ReliabilityHarness.RunForegroundIdleLoop();
        }

        private static void InitializeRelays(GpioController gpio)
        {
            _sirenRelay = OpenRelay(gpio, SirenRelayPin);
            _gateRelay = OpenRelay(gpio, GateRelayPin);
            _gateRelayOffTimer = new Timer(EndGateTrigger, null, Timeout.Infinite, Timeout.Infinite);
        }

        private static GpioPin OpenRelay(GpioController gpio, int pinNumber)
        {
            var pin = gpio.OpenPin(pinNumber, PinMode.Output);
            pin.Write(RelayOff);
            return pin;
        }

        private static void SetSiren(bool on)
        {
            _sirenOn = on;
            _sirenRelay.Write(on ? RelayOn : RelayOff);
            Console.WriteLine("Siren relay " + (on ? "on." : "off."));

            // Confirm the state to Home Assistant only after the relay has switched.
            _sirenSwitch.PublishState(on ? "ON" : "OFF");
        }

        private static void SetGateRelay(bool on)
        {
            // Called from the MQTT receive thread (Home Assistant commands) and the timer thread
            // (end of the pulse).
            lock (GateRelayLock)
            {
                _gateRelayOn = on;
                _gateRelay.Write(on ? RelayOn : RelayOff);

                // On starts the countdown to switch off; off (from the timer, or from Home
                // Assistant during the pulse) cancels it. A timer rather than Thread.Sleep, so the
                // MQTT receive thread is never blocked.
                _gateRelayOffTimer.Change(on ? GateTriggerPulseMs : Timeout.Infinite, Timeout.Infinite);
            }

            Console.WriteLine("Gate relay " + (on ? "on." : "off."));

            // Published outside the lock: the library publishes under its own MQTT lock, and the
            // MQTT receive thread holds that lock when it calls in here, so publishing inside
            // GateRelayLock could deadlock against the timer thread.
            _gateRelaySwitch.PublishState(on ? "ON" : "OFF");
        }

        private static void EndGateTrigger(object state)
        {
            SetGateRelay(false);
        }

        private static void InitializeSensors(GpioController gpio)
        {
            _gateOpenDetectorReedSwitch = OpenReedSwitch(gpio, GateOpenSensorReedPin);
            _gateMotorHousingOpenReedSwitch = OpenReedSwitch(gpio, GateMotorHousingReedPin);

            _gateOpenDetectorReedSwitch.ValueChanged += (s, e) =>
            {
                PublishSensorState("Gate", _gateOpenDetectorReedSwitch, _gateSensor);
            };

            _gateMotorHousingOpenReedSwitch.ValueChanged += (s, e) =>
            {
                PublishSensorState("Gate Motor Box", _gateMotorHousingOpenReedSwitch, _gateMotorSensor);
            };
        }

        private static GpioPin OpenReedSwitch(GpioController gpio, int pinNumber)
        {
            var pin = gpio.OpenPin(pinNumber, PinMode.InputPullDown);
            pin.DebounceTimeout = TimeSpan.FromMilliseconds(ReedDebounceMs);
            return pin;
        }

        private static string ReadSensorState(GpioPin pin)
        {
            return pin.Read() == PinValue.High ? "OFF" : "ON";
        }

        private static void PublishSensorState(string label, GpioPin pin, HomeAssistantSwitch sensor)
        {
            if (pin == null || sensor == null)
            {
                return;
            }

            string state = ReadSensorState(pin);
            bool connected = _homeAssistant != null && _homeAssistant.IsConnected;

            // Report whether it actually went out. PublishState no-ops silently while MQTT is
            // down, so an unqualified log line here would imply a working connection that
            // isn't there.
            Console.WriteLine(label + " is " + (state == "ON" ? "open" : "closed")
                + (connected ? " (published)" : " (MQTT down, not published)"));

            // PublishAllState() resyncs on the next successful connect.
            sensor.PublishState(state);
        }

        private static void PublishAllState()
        {
            if (_homeAssistant == null || !_homeAssistant.IsConnected || _gateOpenDetectorReedSwitch == null || _gateMotorHousingOpenReedSwitch == null)
            {
                return;
            }

            _gateSensor.PublishState(ReadSensorState(_gateOpenDetectorReedSwitch));
            _gateMotorSensor.PublishState(ReadSensorState(_gateMotorHousingOpenReedSwitch));
            _sirenSwitch.PublishState(_sirenOn ? "ON" : "OFF");
            _gateRelaySwitch.PublishState(_gateRelayOn ? "ON" : "OFF");
        }

        private static void InitializeHomeAssistantComponent()
        {
            var device = new HomeAssistantDeviceInfo("gate_sensor", "Gate Sensor", "ESP32-C3");

            _homeAssistant = new HomeAssistantClient(
                device,
                Secrets.MqttBroker,
                MqttPort,
                mqttUsername: Secrets.MqttUsername,
                mqttPassword: Secrets.MqttPassword,
                onMqttMessageReceived: OnHomeAssistantMessageReceived,
                onMqttConnectionClosed: ReliabilityHarness.OnHomeAssistantConnectionClosed);

            _gateSensor = _homeAssistant.AddBinarySensor("gate_reed_sensor", "Gate", deviceClass: HomeAssistantDeviceClass.GarageDoor);
            _gateMotorSensor = _homeAssistant.AddBinarySensor("gate_motor_reed_sensor", "Gate Motor", deviceClass: HomeAssistantDeviceClass.GarageDoor);
            _sirenSwitch = _homeAssistant.AddSwitch("gate_siren_relay", "Siren");
            _gateRelaySwitch = _homeAssistant.AddSwitch("gate_relay", "Gate Relay");

            // Home Assistant commands arrive on the MQTT receive thread.
            _sirenSwitch.OnStateChange += (sender, oldState, newState) =>
            {
                if (newState == "ON")
                {
                    SetSiren(true);
                }
                else if (newState == "OFF")
                {
                    SetSiren(false);
                }
            };

            _gateRelaySwitch.OnStateChange += (sender, oldState, newState) =>
            {
                if (newState == "ON")
                {
                    SetGateRelay(true);
                }
                else if (newState == "OFF")
                {
                    SetGateRelay(false);
                }
            };
        }

        private static void OnHomeAssistantMessageReceived(object sender, MqttMsgPublishEventArgs e)
        {
            // Used to detect a Home Assistant restart and re-publish discovery/state.
            string topic = e.Topic;

            try
            {
                if (topic == HomeAssistantTopics.StatusTopic)
                {
                    string payload = Encoding.UTF8.GetString(e.Message, 0, e.Message.Length).Trim();

                    if (_homeAssistant.IsHomeAssistantOnlineEvent(topic, payload))
                    {
                        Console.WriteLine("HA came online, re-publishing discovery and state.");
                        _homeAssistant.PublishOnline();
                        _homeAssistant.PublishDiscovery();
                        PublishAllState();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("MQTT message processing error: " + ex.Message);
                ReliabilityHarness.RequestMqttReconnect("message handler exception");
            }
        }
    }
}

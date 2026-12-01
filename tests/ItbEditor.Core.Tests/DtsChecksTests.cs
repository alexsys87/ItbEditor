using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;

namespace ItbEditor.Core.Tests;

/// <summary>
/// dtc's checks. The expected findings are what dtc 1.7.0 prints for the same sources
/// ("dtc -I dts -O dtb" and "dtc -I dtb -O dtb").
/// </summary>
public class DtsChecksTests
{
    private const string Board = """
        /dts-v1/;
        / {
        	#address-cells = <1>;
        	#size-cells = <1>;
        	model = "test";
        	compatible = "test,board";

        	clk: clock {
        		#clock-cells = <1>;
        	};
        	gpio: gpio-controller {
        		gpio-controller;
        		#gpio-cells = <2>;
        	};
        	intc: interrupt-controller@1000 {
        		reg = <0x1000 0x100>;
        		interrupt-controller;
        		#interrupt-cells = <3>;
        	};
        	soc {
        		compatible = "simple-bus";
        		#address-cells = <1>;
        		#size-cells = <1>;
        		ranges;
        		uart@2000 {
        			reg = <0x2001 0x100>;
        			clocks = <&clk>;
        			interrupt-parent = <&intc>;
        			interrupts = <1 2>;
        		};
        		dev@3000 {
        			status = "okay";
        		};
        		led {
        			gpios = <&gpio 1>;
        		};
        		i2c@4000 {
        			reg = <0x4000 0x100>;
        			#address-cells = <1>;
        			#size-cells = <0>;
        			sensor@50 {
        				reg = <0x51>;
        			};
        			eeprom@0x50 {
        				reg = <0x50>;
        			};
        		};
        	};
        	aliases {
        		serial0 = "/soc/uart@2000";
        		Bad = "/nowhere";
        	};
        	chosen {
        		bootargs = <1>;
        	};
        	memory@0 {
        		device_type = "memory";
        		reg = <0 0x1000 0>;
        	};
        };
        """;

    private static readonly string[] BoardFindings =
    [
        "reg_format|/memory@0:reg: property has invalid length (12 bytes) (#address-cells == 1, #size-cells == 1)",
        "unit_address_vs_reg|/soc/dev@3000: node has a unit name, but no reg or ranges property",
        "unit_address_format|/soc/i2c@4000/eeprom@0x50: unit name should not have leading \"0x\"",
        "pci_device_reg|Failed prerequisite 'reg_format'",
        "pci_device_bus_num|Failed prerequisite 'reg_format'",
        "simple_bus_reg|Failed prerequisite 'reg_format'",
        "i2c_bus_reg|Failed prerequisite 'reg_format'",
        "spi_bus_reg|Failed prerequisite 'reg_format'",
        "chosen_node_bootargs|/chosen:bootargs: property is not a string",
        "clocks_property|/soc/uart@2000:clocks: property size (4) too small for cell size 1",
        "gpios_property|/soc/led:gpios: property size (8) too small for cell size 2",
        "interrupts_property|/soc/uart@2000:#interrupt-cells: size is (8), expected multiple of 12",
        "alias_paths|/aliases:Bad: aliases property is not a valid node (/nowhere)",
    ];

    private static DtsCompileResult Compile(string source, DtsCompileOptions? options = null) =>
        DtsCompiler.Compile(source, "test.dts", options ?? new DtsCompileOptions { Preprocess = false });

    private static List<string> Findings(DtsCompileResult r) =>
        r.Diagnostics.Where(d => d.Code != null).Select(d => d.Code + "|" + d.Message).Order().ToList();

    [Fact]
    public void Compiling_reports_what_dtc_reports()
    {
        var r = Compile(Board);
        Assert.True(r.Success);
        Assert.Equal(BoardFindings.Order().ToList(), Findings(r));
        Assert.All(r.Diagnostics.Where(d => d.Code != null), d => Assert.Equal(DtsSeverity.Warning, d.Severity));

        // positions: the property, else the node
        Assert.Equal(58, r.Diagnostics.Single(d => d.Code == "reg_format").Line);
        Assert.Equal(31, r.Diagnostics.Single(d => d.Code == "unit_address_vs_reg").Line);
        Assert.Equal(27, r.Diagnostics.Single(d => d.Code == "clocks_property").Line);
        Assert.Contains("[unit_address_vs_reg]", r.Diagnostics.Single(d => d.Code == "unit_address_vs_reg").ToString());
    }

    [Fact]
    public void A_blob_gives_the_same_findings_as_dtc_I_dtb()
    {
        var blob = Compile(Board, new DtsCompileOptions { Preprocess = false, RunChecks = false });
        Assert.DoesNotContain(blob.Diagnostics, d => d.Code != null);
        var findings = DtsChecks.Run(FdtBlob.Read(blob.ToDtb())).Select(f => f.Check + "|" + f.Message).Order().ToList();
        Assert.Equal(BoardFindings.Order().ToList(), findings);
        Assert.Equal("Warning (reg_format): /memory@0:reg: property has invalid length (12 bytes) (#address-cells == 1, #size-cells == 1)",
            DtsChecks.Run(FdtBlob.Read(blob.ToDtb())).First(f => f.Check == "reg_format").ToString());
    }

    private const string Buses = """
        /dts-v1/;
        / {
        	#address-cells = <1>;
        	#size-cells = <1>;
        	clk: clock {
        		#clock-cells = <1>;
        		phandle = <7>;
        	};
        	dev {
        		clocks = <7 0>, <&clk 1>;
        		foo-gpio = <0>;
        	};
        	bus@1000 {
        		compatible = "simple-bus";
        		#address-cells = <1>;
        		#size-cells = <1>;
        		ranges = <0 0x1000 0x100>;
        		node@20 {
        			reg = <0x10 4>;
        		};
        	};
        	i2c {
        		#address-cells = <1>;
        		#size-cells = <0>;
        		chip@80 {
        			reg = <0x80>;
        		};
        	};
        	spi@2000 {
        		reg = <0x2000 0x100>;
        		#address-cells = <1>;
        		#size-cells = <0>;
        		flash@1 {
        			reg = <0>;
        		};
        	};
        };
        """;

    [Fact]
    public void Buses_and_phandle_references()
    {
        string[] fromBlob =
        [
            "i2c_bus_reg|/i2c/chip@80:reg: I2C address must be less than 7-bits, got \"0x80\". Set I2C_TEN_BIT_ADDRESS for 10 bit addresses or fix the property",
            "simple_bus_reg|/bus@1000/node@20: simple-bus unit address format error, expected \"10\"",
            "spi_bus_reg|/spi@2000/flash@1: SPI bus unit address format error, expected \"0\"",
        ];
        // a literal phandle where the source should say &label: only the source knows
        var r = Compile(Buses);
        Assert.Equal(fromBlob.Append("clocks_property|/dev:clocks: cell 0 is not a phandle reference").Order().ToList(), Findings(r));
        var blob = Compile(Buses, new DtsCompileOptions { Preprocess = false, RunChecks = false }).ToDtb();
        Assert.Equal(fromBlob.Order().ToList(), DtsChecks.Run(FdtBlob.Read(blob)).Select(f => f.Check + "|" + f.Message).Order().ToList());
    }

    [Fact]
    public void Checks_are_turned_on_and_off_like_dtc_W_and_E()
    {
        var options = new DtsCompileOptions { Preprocess = false, CheckOptions = new DtsCheckOptions() };
        options.CheckOptions.Enable.Add("deprecated_gpio_property");
        options.CheckOptions.Disable.Add("simple_bus_bridge"); // simple_bus_reg needs it: off too
        var r = Compile(Buses, options);
        Assert.Contains("deprecated_gpio_property|/dev:foo-gpio: '[*-]gpio' is deprecated, use '[*-]gpios' instead", Findings(r));
        Assert.DoesNotContain(Findings(r), f => f.StartsWith("simple_bus_reg", StringComparison.Ordinal));

        var errors = new DtsCompileOptions { Preprocess = false, CheckOptions = new DtsCheckOptions() };
        errors.CheckOptions.Errors.Add("spi_bus_reg");
        var e = Compile(Buses, errors);
        Assert.False(e.Success);
        Assert.Equal(DtsSeverity.Error, e.Diagnostics.Single(d => d.Code == "spi_bus_reg").Severity);

        Assert.DoesNotContain(Compile(Buses, new DtsCompileOptions { Preprocess = false, RunChecks = false }).Diagnostics, d => d.Code != null);
        var bad = new DtsCheckOptions();
        bad.Disable.Add("no_such_check");
        Assert.Throws<ArgumentException>(() => DtsChecks.Run(new FdtTree(), bad));
        Assert.Contains("unit_address_vs_reg", DtsChecks.Names);
        Assert.Equal(new[] { "always_fail", "deprecated_gpio_property", "node_name_chars_strict", "property_name_chars_strict", "unique_unit_address_if_enabled" },
            DtsChecks.OffByDefault.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void A_failed_prerequisite_skips_the_checks_that_need_it()
    {
        var r = Compile("""
            /dts-v1/;
            / {
            	#address-cells = <1 2>;
            	#size-cells = <1>;
            	n@1 { reg = <1 2>; };
            };
            """);
        var f = Findings(r);
        Assert.Contains("address_cells_is_cell|/:#address-cells: property is not a single cell", f);
        Assert.Contains("addr_size_cells|Failed prerequisite 'address_cells_is_cell'", f);
        Assert.Contains("reg_format|Failed prerequisite 'addr_size_cells'", f);
        Assert.Contains("unique_unit_address|Failed prerequisite 'avoid_default_addr_size'", f);
        Assert.Equal(24, f.Count(x => x.Contains("Failed prerequisite", StringComparison.Ordinal))); // as many lines as dtc prints
    }

    [Fact]
    public void After_a_failed_error_check_dtc_runs_no_more_checks()
    {
        // dtc: error = error || run_check(c) - unit_address_vs_reg is not reached
        var r = Compile("""
            /dts-v1/;
            / {
            	node@0 {
            		name = "badthing";
            	};
            };
            """);
        Assert.False(r.Success);
        Assert.Equal(["name_properties|/node@0: \"name\" property is incorrect (\"badthing\" instead of base node name)"], Findings(r));
    }

    [Theory]
    [InlineData("/ { node { }; node { }; };", "duplicate_node_names|/node: Duplicate node name")]
    [InlineData("/ { prop; prop; };", "duplicate_property_names|/:prop: Duplicate property name")]
    [InlineData("/ { node { linux,phandle = <0>; }; };", "explicit_phandles|/node:linux,phandle: bad value (0x0) in linux,phandle property")]
    [InlineData("/ { a { phandle = <1>; }; b { phandle = <1>; }; };", "explicit_phandles|/b: duplicated phandle 0x1 (seen before at /a)")]
    [InlineData("/ { p = <&nosuchlabel>; };", "phandle_references|/: Reference to non-existent node or label \"nosuchlabel\"")]
    [InlineData("/ { label: n1 { }; label: n2 { }; };", "duplicate_label|/n2: Duplicate label 'label' on /n2 and /n1")]
    [InlineData("/ { label: prop1 = \"foo\"; prop2 = \"bar\" label:; };", "duplicate_label|/: Duplicate label 'label' on value of 'prop2' in / and 'prop1' in /")]
    public void Errors_have_dtcs_check_names_and_messages(string body, string expected)
    {
        var r = Compile("/dts-v1/;\n" + body + "\n");
        Assert.False(r.Success);
        Assert.Contains(expected, r.Diagnostics.Where(d => d.Code != null).Select(d => d.Code + "|" + d.Message));
    }

    [Fact]
    public void Names_repeated_in_a_body_that_extends_a_node_override_each_other()
    {
        var r = Compile("""
            /dts-v1/;
            / { a = <1>; lbl: n { x = <1>; }; };
            / { a = <2>; a = <3>; };
            &lbl { x = <2>; x = <3>; };
            """);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Assert.Equal(3u, r.Tree!.Root.GetU32("a"));
        Assert.Equal(3u, r.Tree.FindNode("/n")!.GetU32("x"));
    }

    [Fact]
    public void Include_works_without_the_preprocessor()
    {
        using var tmp = new TempDir();
        File.WriteAllText(tmp.File("base.dtsi"), "/dts-v1/;\n/ { #address-cells = <1>; #size-cells = <0>; };\n");
        File.WriteAllText(tmp.File("main.dts"), "/include/ \"base.dtsi\"\n/ { model = \"x\"; };\n");
        var r = DtsCompiler.Compile(File.ReadAllText(tmp.File("main.dts")), tmp.File("main.dts"), new DtsCompileOptions { Preprocess = false });
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Assert.Equal("x", r.Tree!.Root.GetString("model"));
    }

    [Fact]
    public void Overlays_skip_unresolved_references()
    {
        var r = Compile("""
            /dts-v1/;
            /plugin/;
            &uart { clocks = <&external 1>; interrupt-parent = <&intc>; interrupts = <1>; };
            """);
        Assert.True(r.Success, string.Join("\n", r.Diagnostics));
        Assert.DoesNotContain(r.Diagnostics, d => d.Code is "clocks_property" or "interrupts_property");
        var tree = r.Tree!;
        Assert.DoesNotContain(DtsChecks.Run(tree, isPlugin: true), f => f.Check is "clocks_property" or "interrupts_property");
    }
}

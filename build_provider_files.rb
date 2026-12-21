#!/usr/bin/env ruby
# frozen_string_literal: true

require 'json'
require 'optparse'
require 'psych'
require 'pathname'

ROOT = Pathname.new(__dir__)
SOURCE_DIR = ROOT / 'provider_sources'
OUTPUT_DIR = ROOT / 'providers'
STRING_TAG = 'tag:yaml.org,2002:str'
MERGE_TAG = 'tag:yaml.org,2002:merge'
PROVIDER_ID = /\A[a-z0-9_-]+\z/

class SourceError < StandardError; end

# Psych otherwise silently keeps the last value for a repeated mapping key.
def check_yaml_mappings(node, anchors = {})
  anchors[node.anchor] = node if node.respond_to?(:anchor) && node.anchor && !node.is_a?(Psych::Nodes::Alias)
  if node.is_a?(Psych::Nodes::Mapping)
    keys = {}
    node.children.each_slice(2).with_index do |(key, value), index|
      line = key.start_line + 1
      unless key.is_a?(Psych::Nodes::Scalar)
        raise SourceError, "Line #{line}: mapping keys must be strings."
      end

      merge = key.value == '<<' && (key.tag == MERGE_TAG || (key.plain && !key.tag))
      key.tag = STRING_TAG if key.value == '<<' && !merge
      identity = merge ? nil : key.value
      raise SourceError, "Line #{line}: duplicate mapping key." if keys.key?(identity)

      keys[identity] = true
      if merge && index != 0
        raise SourceError, "Line #{line}: put << first so explicit fields override inherited values."
      end
      if merge && !valid_merge?(value, anchors)
        raise SourceError, "Line #{line}: << requires a mapping or a sequence of mappings."
      end
      check_yaml_mappings(value, anchors)
    end
  else
    node.children&.each { |child| check_yaml_mappings(child, anchors) }
  end
end

def valid_merge?(node, anchors)
  node = anchors[node.anchor] if node.is_a?(Psych::Nodes::Alias)
  return true if node.is_a?(Psych::Nodes::Mapping)
  return false unless node.is_a?(Psych::Nodes::Sequence)

  node.children.all? do |item|
    item = anchors[item.anchor] if item.is_a?(Psych::Nodes::Alias)
    item.is_a?(Psych::Nodes::Mapping)
  end
end

# JSON's encoder would otherwise silently stringify non-string mapping keys.
def check_json_values(value, parents = {})
  case value
  when Hash, Array
    id = value.object_id
    raise SourceError, 'Recursive aliases cannot be represented in JSON.' if parents.key?(id)

    parents[id] = true
    if value.is_a?(Hash)
      raise SourceError, 'Mapping keys must be strings; quote keys such as true or 123.' unless value.keys.all?(String)

      value.each_value { |child| check_json_values(child, parents) }
    else
      value.each { |child| check_json_values(child, parents) }
    end
    parents.delete(id)
  when Float
    raise SourceError, 'Non-finite numbers cannot be represented in JSON.' unless value.finite?
  when String, Integer, TrueClass, FalseClass, NilClass
    # These values have a direct JSON representation.
  else
    raise SourceError, 'Use only values representable in JSON.'
  end
end

def compile_source(path)
  text = path.read(encoding: 'UTF-8')
  stream = Psych.parse_stream(text, filename: path.to_s)
  raise SourceError, 'Expected exactly one YAML document.' unless stream.children.length == 1

  check_yaml_mappings(stream)
  catalog = Psych.safe_load(stream.to_yaml, filename: path.to_s, aliases: true)
  check_json_values(catalog)
  catalog
rescue Psych::SyntaxError => e
  raise SourceError, "#{path.basename}:#{e.line}:#{e.column}: invalid YAML."
rescue Psych::Exception, EncodingError, JSON::GeneratorError, JSON::NestingError, SystemStackError
  raise SourceError, "#{path.basename}: YAML contains an unsupported value, invalid alias, or excessive nesting."
rescue SourceError => e
  raise SourceError, "#{path.basename}: #{e.message}"
end

def build_provider_files(check:)
  paths = SOURCE_DIR.glob('*.{yaml,yml}').sort
  raise SourceError, 'No YAML sources found in provider_sources/.' if paths.empty?

  outputs = {}
  targets = {}
  sources = {}
  failures = []
  paths.each do |path|
    id = path.basename(path.extname).to_s
    raise SourceError, "#{path.basename}: invalid provider id in the filename." unless PROVIDER_ID.match?(id)

    output = OUTPUT_DIR / "#{id}.json"
    raise SourceError, "#{path.basename}: more than one YAML source for #{id}." if targets.key?(output)

    targets[output] = true
    begin
      catalog = compile_source(path)
      outputs[output] = JSON.pretty_generate(catalog) + "\n"
      sources["provider_sources/#{path.basename}"] = catalog
    rescue SourceError => e
      failures << e.message
    rescue JSON::NestingError
      failures << "#{path.basename}: excessive nesting."
    end
  end

  status = validate_sources(sources) unless sources.empty?
  failures.each { |message| report_error(message) }
  return false if !failures.empty? || !status

  stale = OUTPUT_DIR.glob('*.json').sort - outputs.keys
  unless stale.empty?
    names = stale.map { |path| path.basename.to_s }.join(', ')
    raise SourceError, "Generated files have no YAML source: #{names}. Review and remove them explicitly."
  end

  changed = outputs.reject { |path, content| path.file? && path.binread == content.b }
  if check
    unless changed.empty?
      names = changed.keys.map { |path| path.basename.to_s }.join(', ')
      raise SourceError, "Generated files need a rebuild: #{names}. Run ruby build_provider_files.rb."
    end
    puts "Checked #{outputs.length} provider files."
  else
    OUTPUT_DIR.mkpath
    changed.each { |path, content| path.binwrite(content) }
    puts "Built #{outputs.length} provider files (#{changed.length} changed)."
  end
  true
end

def validate_sources(sources)
  payload = JSON.generate(sources, max_nesting: false)
  IO.popen(['python3', (ROOT / 'validate_providers.py').to_s, '--source-stream'], 'w') do |stream|
    stream.write(payload)
  end
  $?.success?
end

def report_error(message)
  prefix = 'Error:'
  prefix = "\e[31m#{prefix}\e[0m" if $stderr.tty? && !ENV.key?('NO_COLOR') && ENV['TERM'] != 'dumb'
  warn "#{prefix} #{message}"
end

if $PROGRAM_NAME == __FILE__
  check = false
  parser = OptionParser.new do |options|
    options.banner = 'Usage: ruby build_provider_files.rb [--check]'
    options.on('--check', 'Check generated provider files without writing.') { check = true }
  end
  begin
    parser.parse!
    raise OptionParser::InvalidArgument, 'Unexpected positional arguments.' unless ARGV.empty?

    exit 1 unless build_provider_files(check: check)
  rescue OptionParser::ParseError, SourceError, SystemCallError => e
    report_error(e.message)
    exit 1
  end
end
